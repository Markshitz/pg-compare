namespace PgCompare.Engine;

public sealed class MigrationWorkspace
{
    private readonly string _spillRoot;
    public ConnectionProfile? SourceProfile { get; private set; }
    public ConnectionProfile? DestinationProfile { get; private set; }
    public ServerIdentity? SourceIdentity { get; private set; }
    public ServerIdentity? DestinationIdentity { get; private set; }
    public SameDatabaseDecision SameDatabaseDecision { get; private set; }
    public List<string> SourceSchemas { get; private set; } = [];
    public List<string> DestinationSchemas { get; private set; } = [];
    public CompareScope? Scope { get; private set; }
    public DatabaseInventory? SourceInventory { get; private set; }
    public DatabaseInventory? DestinationInventory { get; private set; }
    public SchemaCompareResult? Schema { get; private set; }
    public DataCompareResult? Data { get; private set; }
    public RepairPlan? Plan { get; private set; }
    public RepairExecutionReport? Repair { get; private set; }
    public DataCompareResult? Verification { get; private set; }
    public EngineProgress Progress { get; private set; } = new();
    public string? LastError { get; private set; }
    public bool Busy { get; private set; }
    public bool IsSample { get; private set; }
    private bool _sampleApplied;

    public void UseBuiltInHosts(string sourceDatabase, string destinationDatabase)
    {
        SourceProfile = new ConnectionProfile { Host = "test-a", Port = 5432, Database = sourceDatabase, Username = "reader", SslMode = SslModePreference.Disable };
        DestinationProfile = new ConnectionProfile { Host = "test-b", Port = 5432, Database = destinationDatabase, Username = "reader", SslMode = SslModePreference.Disable };
        SourceIdentity = SampleHosts.Identity("test-a", sourceDatabase);
        DestinationIdentity = SampleHosts.Identity("test-b", destinationDatabase);
        SameDatabaseDecision = SameDatabaseDecision.Distinct;
        SourceSchemas = SampleHosts.Schemas(sourceDatabase);
        DestinationSchemas = SampleHosts.Schemas(destinationDatabase);
        IsSample = true;
        _sampleApplied = false;
        Schema = null;
        Data = null;
        Plan = null;
        Repair = null;
        Verification = null;
        LastError = null;
    }

    public MigrationWorkspace(string? spillRoot = null)
    {
        _spillRoot = spillRoot ?? Path.Combine(Path.GetTempPath(), "pgcompare", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_spillRoot);
    }

    public async Task ConnectAsync(ConnectionProfile source, ConnectionProfile destination, CancellationToken cancellationToken)
    {
        await using var sourceSession = await PgSession.OpenAsync(source, true, cancellationToken);
        await using var destinationSession = await PgSession.OpenAsync(destination, true, cancellationToken);
        SourceProfile = source;
        DestinationProfile = destination;
        SourceIdentity = sourceSession.Identity;
        DestinationIdentity = destinationSession.Identity;
        SameDatabaseDecision = SameDatabase.Decide(sourceSession.Identity, destinationSession.Identity);
        SourceSchemas = await CatalogReader.ListUserSchemasAsync(sourceSession.Connection, cancellationToken);
        DestinationSchemas = await CatalogReader.ListUserSchemasAsync(destinationSession.Connection, cancellationToken);
        Schema = null;
        Data = null;
        Plan = null;
        Repair = null;
        Verification = null;
        LastError = SameDatabaseDecision switch
        {
            SameDatabaseDecision.Same => "These connections are the same database. Comparison can run. Repair is blocked.",
            SameDatabaseDecision.Unknown => "System identifier was not readable. Comparison can run. Repair is blocked.",
            _ => null,
        };
    }

    public async Task CompareSchemaAsync(CompareScope scope, IProgress<EngineProgress>? progress, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (scope.Schemas.Count == 0) throw new InvalidOperationException("Select at least one schema to compare.");
        if (IsSample)
        {
            Scope = scope;
            Schema = SampleHosts.Schema(SourceIdentity!, DestinationIdentity!);
            Plan = null;
            Data = null;
            Verification = null;
            return;
        }
        await using var sourceSession = await PgSession.OpenAsync(SourceProfile!, true, cancellationToken);
        await using var destinationSession = await PgSession.OpenAsync(DestinationProfile!, true, cancellationToken);
        progress?.Report(new EngineProgress { Phase = "Schema", Detail = "Reading source catalog" });
        var sourceSchemas = scope.Schemas.ToList();
        var destinationSchemas = scope.Schemas.Select(scope.Map).Distinct().ToList();
        var sourceInventory = await CatalogReader.ReadAsync(sourceSession, sourceSchemas, cancellationToken);
        progress?.Report(new EngineProgress { Phase = "Schema", Detail = "Reading destination catalog" });
        var destinationInventory = await CatalogReader.ReadAsync(destinationSession, destinationSchemas, cancellationToken);
        var schema = SchemaComparer.Compare(sourceInventory, destinationInventory, scope);
        // Publish the results together, so a failed or cancelled read cannot leave a mix of old and new state.
        Scope = scope;
        SourceInventory = sourceInventory;
        DestinationInventory = destinationInventory;
        Schema = schema;
        Plan = null;
        Data = null;
        Verification = null;
    }

    public async Task CompareDataAsync(DataCompareOptions options, IProgress<EngineProgress>? progress, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (IsSample)
        {
            if (Schema is null) throw new InvalidOperationException("Run a schema comparison before comparing data.");
            Data = SampleHosts.Data(SourceIdentity!, DestinationIdentity!, _sampleApplied);
            return;
        }
        if (Scope is null || SourceInventory is null || DestinationInventory is null)
            throw new InvalidOperationException("Run a schema comparison before comparing data.");
        await using var sourceSession = await PgSession.OpenAsync(SourceProfile!, true, cancellationToken);
        await using var destinationSession = await PgSession.OpenAsync(DestinationProfile!, true, cancellationToken);
        var spill = Path.Combine(_spillRoot, "data-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        Data = await DataComparer.CompareAsync(sourceSession, destinationSession, SourceInventory, DestinationInventory, Scope, options, spill, progress, cancellationToken);
        Plan = null;
        Verification = null;
    }

    public void BuildPlan(RepairBuildOptions options)
    {
        if (IsSample)
        {
            if (Schema is null) throw new InvalidOperationException("Schema comparison is required before a repair plan.");
            Plan = SampleHosts.Plan(SourceIdentity!, DestinationIdentity!, Data, options);
            return;
        }
        if (Schema is null || SourceInventory is null || DestinationInventory is null || Scope is null)
            throw new InvalidOperationException("Schema comparison is required before a repair plan.");
        Plan = RepairPlanner.Build(Schema, Data, SourceInventory, DestinationInventory, Scope, options);
    }

    public async Task ApplyAsync(ApplyRequest request, IProgress<EngineProgress>? progress, CancellationToken cancellationToken)
    {
        if (IsSample)
        {
            if (Plan is null) throw new InvalidOperationException("Build a repair plan before applying it.");
            Repair = SampleHosts.Applied(Plan, request);
            _sampleApplied = true;
            return;
        }
        if (Plan is null || Scope is null || SourceInventory is null)
            throw new InvalidOperationException("Build a repair plan before applying it.");
        SameDatabase.EnsureRepairAllowed(SourceIdentity!, DestinationIdentity!);
        Repair = await RepairApplier.ApplyAsync(SourceProfile!, DestinationProfile!, Plan, Scope, SourceInventory, request, progress, cancellationToken);
    }

    public async Task VerifyAsync(DataCompareOptions options, IProgress<EngineProgress>? progress, CancellationToken cancellationToken)
    {
        await CompareSchemaAsync(Scope!, progress, cancellationToken);
        await CompareDataAsync(options, progress, cancellationToken);
        Verification = Data;
    }

    private void EnsureConnected()
    {
        if (SourceProfile is null || DestinationProfile is null)
            throw new InvalidOperationException("Connect to the source and destination before comparing.");
    }
}
