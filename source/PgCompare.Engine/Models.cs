namespace PgCompare.Engine;

public enum FindingKind
{
    Matching,
    MissingOnDestination,
    DestinationOnly,
    Different,
    Unsupported,
    Failed,
}

public enum Completeness
{
    Complete,
    Partial,
    Failed,
    Blocked,
}

public enum DataCompareMode
{
    Quick,
    Exact,
}

public sealed class CompareScope
{
    public List<string> Schemas { get; set; } = [];
    public Dictionary<string, string> SchemaMap { get; set; } = new(StringComparer.Ordinal);
    public List<TableSelection> Tables { get; set; } = [];

    public string Map(string sourceSchema) =>
        SchemaMap.TryGetValue(sourceSchema, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
            ? mapped
            : sourceSchema;

    public bool IncludesTable(string schema, string table)
    {
        if (Tables.Count == 0) return true;
        return Tables.Any(item => item.Schema == schema && item.Table == table && item.Selected);
    }
}

public sealed class TableSelection
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public bool Selected { get; set; } = true;
    public List<string> KeyColumns { get; set; } = [];
}

public sealed class EngineProgress
{
    public string Phase { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Completed { get; set; }
    public int Total { get; set; }
    public long ElapsedMs { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
}

public sealed class ColumnInfo
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public string FormattedType { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string TypeCategory { get; set; } = "";
    public char TypeType { get; set; }
    public string? ElementTypeName { get; set; }
    public bool NotNull { get; set; }
    public string Identity { get; set; } = "";
    public string Generated { get; set; } = "";
    public string? DefaultExpression { get; set; }
    public string? Collation { get; set; }
    public bool NonDefaultCollation { get; set; }
    public string Signature =>
        string.Join('|', FormattedType, NotNull ? "notnull" : "null", Identity, Generated, SqlText.Normalize(DefaultExpression), NonDefaultCollation ? Collation ?? "" : "");
}

public sealed class TableInfo
{
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public char Kind { get; set; }
    public bool IsPartition { get; set; }
    public char Persistence { get; set; }
    public bool RowSecurity { get; set; }
    public bool ForceRowSecurity { get; set; }
    public string Owner { get; set; } = "";
    public string? Acl { get; set; }
    public string? PartitionKey { get; set; }
    public bool SelectGranted { get; set; }
    public List<ColumnInfo> Columns { get; set; } = [];
    public bool IsOrdinaryTable => Kind == 'r' && !IsPartition;
    public bool IsPartitioned => Kind == 'p';
    public bool IsForeign => Kind == 'f';
}

public sealed class ConstraintInfo
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public char Type { get; set; }
    public string Definition { get; set; } = "";
    public bool Validated { get; set; }
    public string? ReferencedSchema { get; set; }
    public string? ReferencedTable { get; set; }
    public bool Deferrable { get; set; }
    public bool Deferred { get; set; }
    public List<string> Columns { get; set; } = [];
}

public sealed class IndexInfo
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public string Definition { get; set; } = "";
    public bool Unique { get; set; }
    public bool Primary { get; set; }
    public bool Partial { get; set; }
    public bool BacksConstraint { get; set; }
    public bool NullsNotDistinct { get; set; }
    public List<string> Columns { get; set; } = [];
    public bool HasExpressions { get; set; }
}

public sealed class SequenceInfo
{
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public string? DataType { get; set; }
    public string? StartValue { get; set; }
    public string? MinValue { get; set; }
    public string? MaxValue { get; set; }
    public string? Increment { get; set; }
    public bool Cycle { get; set; }
    public string? Cache { get; set; }
    public string? LastValue { get; set; }
    public string? OwnedSchema { get; set; }
    public string? OwnedTable { get; set; }
    public string? OwnedColumn { get; set; }
    public string DefinitionSignature =>
        string.Join('|', DataType, StartValue, MinValue, MaxValue, Increment, Cycle, Cache, OwnedSchema, OwnedTable, OwnedColumn);
}

public sealed class RoutineInfo
{
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public char Kind { get; set; }
    public string IdentityArguments { get; set; } = "";
    public string? Result { get; set; }
    public string Language { get; set; } = "";
    public string? Definition { get; set; }
    public bool SupportedLanguage { get; set; }
}

public sealed class TriggerInfo
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public string Definition { get; set; } = "";
    public string Enabled { get; set; } = "";
}

public sealed class ViewInfo
{
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Materialized { get; set; }
    public string Definition { get; set; } = "";
}

public sealed class PolicyInfo
{
    public string Schema { get; set; } = "";
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string? UsingExpression { get; set; }
    public string? CheckExpression { get; set; }
}

public sealed class EnumInfo
{
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public string Labels { get; set; } = "";
}

public sealed class ExtensionInfo
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
}

public sealed class DatabaseInventory
{
    public ServerIdentity Server { get; set; } = new();
    public List<string> Schemas { get; set; } = [];
    public List<TableInfo> Tables { get; set; } = [];
    public List<ConstraintInfo> Constraints { get; set; } = [];
    public List<IndexInfo> Indexes { get; set; } = [];
    public List<SequenceInfo> Sequences { get; set; } = [];
    public List<RoutineInfo> Routines { get; set; } = [];
    public List<TriggerInfo> Triggers { get; set; } = [];
    public List<ViewInfo> Views { get; set; } = [];
    public List<PolicyInfo> Policies { get; set; } = [];
    public List<EnumInfo> Enums { get; set; } = [];
    public List<ExtensionInfo> Extensions { get; set; } = [];
    public List<string> Failures { get; set; } = [];
}

public sealed class Finding
{
    public string ObjectType { get; set; } = "";
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Parent { get; set; }
    public string ObjectId { get; set; } = "";
    public FindingKind Kind { get; set; }
    public string? SourceDefinition { get; set; }
    public string? DestinationDefinition { get; set; }
    public string? Detail { get; set; }
    public bool ReportOnly { get; set; }
    public bool Repairable { get; set; }
}

public sealed class SchemaCompareResult
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public ServerIdentity Source { get; set; } = new();
    public ServerIdentity Destination { get; set; } = new();
    public CompareScope Scope { get; set; } = new();
    public List<Finding> Findings { get; set; } = [];
    public string Fingerprint { get; set; } = "";
    public bool FullyMatched { get; set; }
    public string Verdict { get; set; } = "";
    public List<string> Warnings { get; set; } = [];
    public Dictionary<string, int> Counts { get; set; } = [];
}

public sealed class DataCompareOptions
{
    public DataCompareMode Mode { get; set; } = DataCompareMode.Exact;
    public int BatchSize { get; set; } = 2000;
    public int PreviewLimit { get; set; } = 50;
    public bool QuickFingerprints { get; set; }
    public int FingerprintChunkSize { get; set; } = 5000;
}

public sealed class ColumnDiff
{
    public string Column { get; set; } = "";
    public string? Source { get; set; }
    public string? Destination { get; set; }
    // Column metadata carried into spill files so exported scripts can build typed literals.
    public string? TypeName { get; set; }
    public string? Generated { get; set; }
    public string? Identity { get; set; }
}

public sealed class RowPreview
{
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public List<ColumnDiff> Columns { get; set; } = [];
}

public sealed class TableDataResult
{
    public string Schema { get; set; } = "";
    public string MappedSchema { get; set; } = "";
    public string Table { get; set; } = "";
    public string? KeyDescription { get; set; }
    public bool RepairAllowed { get; set; }
    public Completeness Completeness { get; set; }
    public string? Error { get; set; }
    public long? SourceCount { get; set; }
    public long? DestinationCount { get; set; }
    public long Matching { get; set; }
    public long MissingOnDestination { get; set; }
    public long DestinationOnly { get; set; }
    public long Changed { get; set; }
    public bool QuickDoesNotProveEquality { get; set; }
    public int? FingerprintMismatchedChunks { get; set; }
    public List<string> Notes { get; set; } = [];
    public List<string> ComparedColumns { get; set; } = [];
    public List<string> ExcludedColumns { get; set; } = [];
    public List<RowPreview> Preview { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SpillFile { get; set; }
}

public sealed class DataCompareResult
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public DataCompareMode Mode { get; set; }
    public ServerIdentity Source { get; set; } = new();
    public ServerIdentity Destination { get; set; } = new();
    public string ConsistencyNote { get; set; } = "";
    public bool FullyMatched { get; set; }
    public string Verdict { get; set; } = "";
    public List<TableDataResult> Tables { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public DataCompareOptions Options { get; set; } = new();
}

public enum RepairKind
{
    CreateSchema,
    CreateTable,
    AddColumn,
    InsertMissingRows,
    CreateIndex,
    AddConstraint,
    UpdateChangedRows,
    AdvanceSequence,
}

public sealed class RepairAction
{
    public string Id { get; set; } = "";
    public RepairKind Kind { get; set; }
    public string ObjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public string SqlPreview { get; set; } = "";
    public long? EstimatedRows { get; set; }
    public bool SelectedByDefault { get; set; }
    public bool ApplySupported { get; set; }
    public string? BlockReason { get; set; }
    public List<string> DependsOn { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SpillFile { get; set; }
    public string? TableSchema { get; set; }
    public string? TableName { get; set; }
}

public sealed class RepairPlan
{
    public string PlanId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Fingerprint { get; set; } = "";
    public ServerIdentity Source { get; set; } = new();
    public ServerIdentity Destination { get; set; } = new();
    public List<RepairAction> Actions { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Blockers { get; set; } = [];
    public string TransactionNote { get; set; } = "";
    public string BackupNote { get; set; } = "";
    public bool SequenceChangesAreRollbackSafe { get; set; }
}

public sealed class ScriptExport
{
    public string Directory { get; set; } = "";
    public List<string> Files { get; set; } = [];
}

public sealed class ApplyRequest
{
    public bool Approve { get; set; }
    public string ConfirmationDatabase { get; set; } = "";
    public List<string> ActionIds { get; set; } = [];
    public bool IncludeChangedRowUpdates { get; set; }
    public bool IncludeSequenceAdvances { get; set; }
}

public sealed class ActionOutcome
{
    public string ActionId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public long Inserted { get; set; }
    public long Skipped { get; set; }
    public long Conflicted { get; set; }
    public long Failed { get; set; }
    public long Updated { get; set; }
    public long Stale { get; set; }
    public string? Error { get; set; }
    public List<string> Notes { get; set; } = [];
}

public sealed class RepairExecutionReport
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public bool Partial { get; set; }
    public string Summary { get; set; } = "";
    public List<ActionOutcome> Outcomes { get; set; } = [];
    public List<string> Notes { get; set; } = [];
}
