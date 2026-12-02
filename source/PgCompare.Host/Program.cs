using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using PgCompare.Engine;

if (OperatingSystem.IsWindows())
    WindowsConsole.Open();

try
{
var port = 8090;
var portText = Environment.GetEnvironmentVariable("PGCOMPARE_PORT");
if (int.TryParse(portText, out var requested) && requested is > 0 and < 65536)
    port = requested;
var listenUrl = $"http://127.0.0.1:{port}";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.WebHost.UseUrls(listenUrl);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var app = builder.Build();
// Only answer requests addressed to this computer. A web page that tricks the browser into resolving its own name
// to 127.0.0.1 (DNS rebinding) would otherwise be able to call this API.
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is "127.0.0.1" or "localhost" or "[::1]")
    {
        await next();
        return;
    }
    context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
    await context.Response.WriteAsync("PG Compare only answers requests addressed to 127.0.0.1 or localhost.");
});
var desktopPage = LoadDesktopPage();

app.MapGet("/", () => Results.Content(desktopPage, "text/html; charset=utf-8"));
app.MapGet("/api/health", () => Results.Ok(new
{
    ok = true,
    product = "PG Compare",
    supportedPostgreSql = VersionSupport.Describe(),
    requiresInstall = false,
}));

app.MapPost("/api/browse", async (ProfileBody body, CancellationToken cancellationToken) =>
{
    try
    {
        if (SampleHosts.IsHost(body.Host))
        {
            var identity = SampleHosts.Identity(body.Host, string.IsNullOrWhiteSpace(body.Database) ? "postgres" : body.Database);
            return Results.Ok(new
            {
                maintenanceDatabase = "postgres",
                databases = SampleHosts.Databases(body.Host),
                tlsValidationEnabled = false,
                redacted = "built-in test host " + identity.Host,
                identity = Identity(identity),
            });
        }
        var result = await ServerBrowser.BrowseAsync(body.ToProfile(), cancellationToken);
        return Results.Ok(new
        {
            result.MaintenanceDatabase,
            result.Databases,
            result.TlsValidationEnabled,
            result.Redacted,
            identity = Identity(result.Identity),
        });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { error = PgErrors.Describe(ex) });
    }
});

app.MapPost("/api/sessions", async (SessionBody body, CancellationToken cancellationToken) =>
{
    try
    {
        var session = new WorkSession();
        if (SampleHosts.IsHost(body.Source.Host) || SampleHosts.IsHost(body.Destination.Host))
        {
            if (!SampleHosts.IsHost(body.Source.Host) || !SampleHosts.IsHost(body.Destination.Host))
                return Results.BadRequest(new { error = "A test host can only be compared with the other test host." });
            session.Workspace.UseBuiltInHosts(body.Source.Database, body.Destination.Database);
        }
        else
            await session.Workspace.ConnectAsync(body.Source.ToProfile(), body.Destination.ToProfile(), cancellationToken);
        var id = Guid.NewGuid().ToString("n");
        AppState.Sessions[id] = session;
        return Results.Ok(Snapshot(id, session));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { error = PgErrors.Describe(ex) });
    }
});

app.MapGet("/api/sessions/{id}", (string id) =>
    AppState.Sessions.TryGetValue(id, out var session) ? Results.Ok(Snapshot(id, session)) : Results.NotFound(new { error = "Session expired. Connect again." }));

app.MapPost("/api/sessions/{id}/cancel", (string id) =>
{
    if (!AppState.Sessions.TryGetValue(id, out var session)) return Results.NotFound(new { error = "Session expired." });
    session.Cancel.Cancel();
    return Results.Ok(new { cancelled = true });
});

app.MapPost("/api/sessions/{id}/schema", (string id, ScopeBody body) =>
    Start(id, "Comparing schema", (session, token, progress) => session.Workspace.CompareSchemaAsync(body.ToScope(), progress, token)));

app.MapPost("/api/sessions/{id}/data", (string id, DataBody body) =>
    Start(id, "Comparing data", (session, token, progress) => session.Workspace.CompareDataAsync(body.ToOptions(), progress, token)));

app.MapPost("/api/sessions/{id}/plan", (string id, PlanBody body) =>
{
    if (!AppState.Sessions.TryGetValue(id, out var session)) return Results.NotFound(new { error = "Session expired." });
    try
    {
        session.Workspace.BuildPlan(new RepairBuildOptions
        {
            OfferChangedRowUpdates = body.OfferChangedRowUpdates,
            OfferSequenceAdvances = body.OfferSequenceAdvances,
        });
        return Results.Ok(Snapshot(id, session));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = PgErrors.Describe(ex) });
    }
});

app.MapPost("/api/sessions/{id}/apply", (string id, ApplyBody body) =>
    Start(id, "Applying fixes", (session, token, progress) => session.Workspace.ApplyAsync(new ApplyRequest
    {
        Approve = body.Approve,
        ConfirmationDatabase = body.ConfirmationDatabase ?? "",
        ActionIds = body.ActionIds ?? [],
        IncludeChangedRowUpdates = body.IncludeChangedRowUpdates,
        IncludeSequenceAdvances = body.IncludeSequenceAdvances,
    }, progress, token)));

app.MapPost("/api/sessions/{id}/verify", (string id) =>
    Start(id, "Verifying", (session, token, progress) => session.Workspace.VerifyAsync(new DataCompareOptions { Mode = DataCompareMode.Exact, PreviewLimit = 50 }, progress, token)));

app.MapPost("/api/sessions/{id}/scripts", (string id, ScriptBody body) =>
{
    if (!AppState.Sessions.TryGetValue(id, out var session)) return Results.NotFound(new { error = "Session expired." });
    if (session.Workspace.Plan is null) return Results.BadRequest(new { error = "Build a repair plan first." });
    try
    {
        var written = Reports.WriteReviewScripts(session.Workspace.Plan, body.ActionIds ?? []);
        return Results.Ok(new { directory = written.Directory, files = written.Files, executed = false });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = PgErrors.Describe(ex) });
    }
});

app.MapGet("/api/sessions/{id}/export", (string id, string format) =>
{
    if (!AppState.Sessions.TryGetValue(id, out var session)) return Results.NotFound(new { error = "Session expired." });
    var workspace = session.Workspace;
    var selected = workspace.Plan?.Actions.Where(action => action.SelectedByDefault).Select(action => action.Id) ?? [];
    return format switch
    {
        "csv" when workspace.Data is not null => Results.Text(Reports.Csv(workspace.Verification ?? workspace.Data), "text/csv"),
        "json" => Results.Text(Reports.Json(new
        {
            workspace.SourceIdentity,
            workspace.DestinationIdentity,
            workspace.Schema,
            data = workspace.Verification ?? workspace.Data,
            workspace.Plan,
            workspace.Repair,
            workspace.Verification,
        }), "application/json"),
        "sql" when workspace.Plan is not null => Results.Text(Reports.SqlScript(workspace.Plan, selected), "text/plain"),
        "html" => Results.Text(Reports.Html(workspace.Schema, workspace.Data, workspace.Plan, workspace.Repair, workspace.Verification), "text/html"),
        _ => Results.BadRequest(new { error = "Nothing to export yet." }),
    };
});

#if PGCOMPARE_DEMO
app.MapPost("/api/demo/reset", async (CancellationToken cancellationToken) =>
{
    try
    {
        var admin = new ConnectionProfile
        {
            Host = "127.0.0.1",
            Port = 5432,
            Database = "postgres",
            Username = "postgres",
            Password = "",
            SslMode = SslModePreference.Disable,
            ApplicationName = "PG Compare",
        };
        await DemoSeeder.SeedAsync(admin, cancellationToken);
        return Results.Ok(new
        {
            host = "127.0.0.1",
            port = 5432,
            username = "pgcompare_app",
            password = DemoSeeder.FixturePassword,
            sslMode = "disable",
            sourceDatabase = DemoSeeder.SourceDatabase,
            destinationDatabase = DemoSeeder.DestinationDatabase,
            note = "Local sample only. TLS is off because this server has no certificate. Your own servers should keep certificate verification on.",
        });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { error = PgErrors.Describe(ex) });
    }
});
#endif

Console.WriteLine("PG Compare is running on this computer only.");
Console.WriteLine("It listens on 127.0.0.1 port " + port + ". Other computers cannot connect to it.");
Console.WriteLine("It does not start other programs and it does not connect to the internet.");
Console.WriteLine("Leave this window open. Closing it stops the program.");
Console.WriteLine("Open a browser on this PC and go to " + listenUrl + "/");

app.Run();
}
catch (Exception ex)
{
    Console.WriteLine();
    Console.WriteLine("PG Compare stopped before it could stay open.");
    Console.WriteLine(ex.Message);
    Console.WriteLine();
    Console.WriteLine("If the message says ASP.NET Core or the shared framework is missing, install the Windows x64 ASP.NET Core Runtime 10:");
    Console.WriteLine("https://dotnet.microsoft.com/download/dotnet/10.0");
    Console.WriteLine("Choose ASP.NET Core Runtime, not the SDK.");
    Console.WriteLine();
    Console.WriteLine("Press Enter to close.");
    Console.ReadLine();
}

static string LoadDesktopPage()
{
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PgCompare.Host.DesktopPage.html")
        ?? throw new InvalidOperationException("The PG Compare page is missing from the program.");
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
}

IResult Start(string id, string phase, Func<WorkSession, CancellationToken, IProgress<EngineProgress>, Task> work)
{
    if (!AppState.Sessions.TryGetValue(id, out var session)) return Results.NotFound(new { error = "Session expired." });
    if (session.Running is { IsCompleted: false }) return Results.Conflict(new { error = "A comparison is already running." });
    session.Cancel = new CancellationTokenSource();
    session.Phase = phase;
    session.Error = null;
    var progress = new Progress<EngineProgress>(report => session.Progress = report);
    session.Running = Task.Run(async () =>
    {
        try
        {
            await work(session, session.Cancel.Token, progress);
            session.Phase = "idle";
        }
        catch (OperationCanceledException)
        {
            session.Phase = "cancelled";
            session.Error = "Cancelled.";
        }
        catch (Exception ex)
        {
            session.Phase = "error";
            session.Error = PgErrors.Describe(ex);
        }
    });
    return Results.Accepted($"/api/sessions/{id}", Snapshot(id, session));
}

object Snapshot(string id, WorkSession session)
{
    var workspace = session.Workspace;
    return new
    {
        id,
        phase = session.Phase,
        error = session.Error,
        progress = session.Progress,
        sameDatabase = workspace.SameDatabaseDecision.ToString(),
        repairBlocked = workspace.SameDatabaseDecision != SameDatabaseDecision.Distinct,
        source = workspace.SourceIdentity is null ? null : Identity(workspace.SourceIdentity),
        destination = workspace.DestinationIdentity is null ? null : Identity(workspace.DestinationIdentity),
        sourceSchemas = workspace.SourceSchemas,
        destinationSchemas = workspace.DestinationSchemas,
        schema = workspace.Schema,
        data = workspace.Verification ?? workspace.Data,
        plan = workspace.Plan,
        repair = workspace.Repair,
        verification = workspace.Verification,
    };
}

object Identity(ServerIdentity identity) => new
{
    identity.Display,
    identity.Host,
    identity.Port,
    identity.Database,
    identity.UserName,
    identity.Version,
    identity.MajorVersion,
    identity.Encoding,
    identity.IsSuperuser,
    identity.InRecovery,
    identity.ServerAddress,
    identity.ServerPort,
    identity.SystemIdentifier,
    supported = identity.MajorVersion is >= VersionSupport.MinMajor and <= VersionSupport.MaxMajor,
};

sealed class WorkSession
{
    public MigrationWorkspace Workspace { get; } = new();
    public CancellationTokenSource Cancel { get; set; } = new();
    public Task? Running { get; set; }
    public string Phase { get; set; } = "idle";
    public string? Error { get; set; }
    public EngineProgress Progress { get; set; } = new();
}

sealed class ProfileBody
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 5432;
    public string Database { get; set; } = "";
    public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string SslMode { get; set; } = "verifyFull";
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public int StatementTimeoutMs { get; set; }
    public int LockTimeoutMs { get; set; }

    public ConnectionProfile ToProfile() => new()
    {
        Host = Host,
        Port = Port,
        Database = string.IsNullOrWhiteSpace(Database) ? "postgres" : Database.Trim(),
        Username = Username,
        Password = Password,
        SslMode = SslMode.ToLowerInvariant() switch
        {
            "disable" => SslModePreference.Disable,
            "prefer" => SslModePreference.Prefer,
            "require" => SslModePreference.Require,
            "verifyca" => SslModePreference.VerifyCA,
            _ => SslModePreference.VerifyFull,
        },
        ConnectTimeoutSeconds = ConnectTimeoutSeconds < 1 ? 15 : ConnectTimeoutSeconds,
        StatementTimeoutMs = StatementTimeoutMs,
        LockTimeoutMs = LockTimeoutMs,
        ApplicationName = "PG Compare",
    };
}

sealed class SessionBody
{
    public ProfileBody Source { get; set; } = new();
    public ProfileBody Destination { get; set; } = new();
}

sealed class ScopeBody
{
    public List<string> Schemas { get; set; } = [];
    public Dictionary<string, string> SchemaMap { get; set; } = new();

    public CompareScope ToScope() => new() { Schemas = Schemas, SchemaMap = SchemaMap };
}

sealed class DataBody
{
    public string Mode { get; set; } = "exact";
    public int BatchSize { get; set; } = 2000;
    public int PreviewLimit { get; set; } = 50;
    public bool QuickFingerprints { get; set; }

    public DataCompareOptions ToOptions() => new()
    {
        Mode = Mode.Equals("quick", StringComparison.OrdinalIgnoreCase) ? DataCompareMode.Quick : DataCompareMode.Exact,
        BatchSize = BatchSize < 1 ? 2000 : BatchSize,
        PreviewLimit = PreviewLimit < 1 ? 50 : PreviewLimit,
        QuickFingerprints = QuickFingerprints,
    };
}

sealed class ScriptBody
{
    public List<string>? ActionIds { get; set; }
}

sealed class PlanBody
{
    public bool OfferChangedRowUpdates { get; set; }
    public bool OfferSequenceAdvances { get; set; }
}

sealed class ApplyBody
{
    public bool Approve { get; set; }
    public string? ConfirmationDatabase { get; set; }
    public List<string>? ActionIds { get; set; }
    public bool IncludeChangedRowUpdates { get; set; }
    public bool IncludeSequenceAdvances { get; set; }
}

static class AppState
{
    public static readonly ConcurrentDictionary<string, WorkSession> Sessions = new();
}

static class WindowsConsole
{
    public static void Open()
    {
        if (!AttachConsole(-1))
            AllocConsole();
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();
}
