using System.Text.Json;

namespace PgCompare.Engine;

public static class SampleHosts
{
    public static bool IsHost(string? host)
    {
        var name = host?.Trim();
        return string.Equals(name, "test-a", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "test-b", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> Databases(string host) =>
        host.Trim().Equals("test-a", StringComparison.OrdinalIgnoreCase)
            ? ["billing", "warehouse"]
            : ["billing", "warehouse", "reporting"];

    public static ServerIdentity Identity(string host, string database)
    {
        var original = host.Trim().Equals("test-a", StringComparison.OrdinalIgnoreCase);
        return new ServerIdentity
        {
            Host = original ? "test-a" : "test-b",
            Port = 5432,
            Database = database,
            DatabaseOid = original ? 1001 : 2001,
            UserName = "reader",
            SessionUser = "reader",
            Version = "14.15",
            VersionNum = 140015,
            MajorVersion = 14,
            Encoding = "UTF8",
            ServerAddress = "built-in",
            ServerPort = 5432,
            SystemIdentifier = original ? 14001 : 14002,
        };
    }

    public static List<string> Schemas(string database) => database switch
    {
        "warehouse" => ["public", "stock"],
        "reporting" => ["public", "report"],
        _ => ["app", "public"],
    };

    public static SchemaCompareResult Schema(ServerIdentity source, ServerIdentity destination)
    {
        var findings = new List<Finding>();
        var pair = source.Database + "->" + destination.Database;
        if (pair == "billing->billing")
        {
            findings.Add(Match("schema", "app", "app"));
            findings.Add(Match("table", "app", "account", "account"));
            findings.Add(new Finding
            {
                ObjectType = "index", Schema = "app", Name = "account_customer", Parent = "account",
                ObjectId = "index|app.account_customer", Kind = FindingKind.MissingOnDestination,
                Detail = "The index exists on server A and did not migrate.", Repairable = true,
            });
        }
        else if (pair == "warehouse->warehouse")
        {
            findings.Add(Match("schema", "stock", "stock"));
            findings.Add(Match("table", "stock", "item", "item"));
        }
        else
        {
            findings.Add(new Finding
            {
                ObjectType = "schema", Schema = source.Database == "warehouse" ? "stock" : "app", Name = source.Database == "warehouse" ? "stock" : "app",
                ObjectId = "schema|missing", Kind = FindingKind.MissingOnDestination,
                Detail = "This schema is on server A and not on server B.", Repairable = true,
            });
        }

        var missing = findings.Count(item => item.Kind != FindingKind.Matching);
        return new SchemaCompareResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            EndedAt = DateTimeOffset.UtcNow,
            Source = source,
            Destination = destination,
            Findings = findings,
            FullyMatched = missing == 0,
            Verdict = missing == 0 ? "Schema matches." : missing + " schema difference(s). This is the built-in test pair, not your servers.",
            Fingerprint = "sample-" + pair,
        };
    }

    public static DataCompareResult Data(ServerIdentity source, ServerIdentity destination, bool applied)
    {
        var tables = new List<TableDataResult>();
        if (source.Database == "billing" && destination.Database == "billing")
        {
            tables.Add(new TableDataResult
            {
                Schema = "app", MappedSchema = "app", Table = "account",
                KeyDescription = "id", Completeness = Completeness.Complete, RepairAllowed = !applied,
                SourceCount = 3, DestinationCount = applied ? 3 : 2,
                Matching = applied ? 3 : 2, MissingOnDestination = applied ? 0 : 1,
                Preview = applied ? [] : [new RowPreview
                {
                    Kind = "missing", Key = "id=2",
                    Columns = [new ColumnDiff { Column = "id", Source = "2" }, new ColumnDiff { Column = "customer_id", Source = "3" }, new ColumnDiff { Column = "balance", Source = "5.50" }],
                }],
            });
            tables.Add(new TableDataResult
            {
                Schema = "app", MappedSchema = "app", Table = "customer",
                KeyDescription = "id", Completeness = Completeness.Complete, RepairAllowed = true,
                SourceCount = 4, DestinationCount = 4, Matching = 3, Changed = 1,
                Preview = [new RowPreview
                {
                    Kind = "changed", Key = "id=3",
                    Columns = [new ColumnDiff { Column = "name", Source = "North", Destination = "North Ltd" }],
                }],
            });
        }
        else if (source.Database == "warehouse" && destination.Database == "warehouse")
        {
            tables.Add(new TableDataResult
            {
                Schema = "stock", MappedSchema = "stock", Table = "item",
                Completeness = Completeness.Complete, SourceCount = 10, DestinationCount = 10, Matching = 10,
            });
        }
        else
        {
            tables.Add(new TableDataResult
            {
                Schema = source.Database == "warehouse" ? "stock" : "app",
                MappedSchema = source.Database == "warehouse" ? "stock" : "app",
                Table = source.Database == "warehouse" ? "item" : "account",
                Completeness = Completeness.Complete, RepairAllowed = false,
                SourceCount = 3, DestinationCount = 0, MissingOnDestination = 3,
                Notes = ["The destination database does not have this table."],
            });
        }

        var missing = tables.Sum(item => item.MissingOnDestination + item.Changed + item.DestinationOnly);
        return new DataCompareResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            EndedAt = DateTimeOffset.UtcNow,
            Mode = DataCompareMode.Exact,
            Source = source,
            Destination = destination,
            FullyMatched = missing == 0,
            Verdict = missing == 0 ? "Rows match." : "Some rows did not migrate. Built-in test data only.",
            Tables = tables,
            ConsistencyNote = "Built-in test hosts. No real PostgreSQL server was contacted.",
        };
    }

    public static RepairPlan Plan(ServerIdentity source, ServerIdentity destination, DataCompareResult? data, RepairBuildOptions options)
    {
        var actions = new List<RepairAction>();
        if (source.Database == "billing" && destination.Database == "billing")
        {
            actions.Add(Action("index:app.account_customer", RepairKind.CreateIndex, "Create index account_customer",
                "CREATE INDEX account_customer ON app.account (customer_id);", "app", "account", true));
            if (data?.Tables.Any(item => item.Table == "account" && item.MissingOnDestination > 0) == true)
                actions.Add(InsertAccount());
            if (options.OfferChangedRowUpdates)
                actions.Add(Action("update:app.customer", RepairKind.UpdateChangedRows, "Update 1 changed row in app.customer",
                    "UPDATE app.customer SET name = 'North' WHERE id = 3 AND name = 'North Ltd';", "app", "customer", false));
            if (options.OfferSequenceAdvances)
                actions.Add(Action("sequence:app.account_id_seq", RepairKind.AdvanceSequence, "Advance sequence account_id_seq up, never down",
                    "SELECT setval('app.account_id_seq', GREATEST((SELECT last_value FROM app.account_id_seq), 3), true);", "app", "account", false));
        }
        else if (source.Database != destination.Database)
        {
            var schema = source.Database == "warehouse" ? "stock" : "app";
            actions.Add(Action("schema:" + schema, RepairKind.CreateSchema, "Create schema " + schema,
                "CREATE SCHEMA " + schema + ";", schema, null, true));
        }

        return new RepairPlan
        {
            PlanId = "sample",
            CreatedAt = DateTimeOffset.UtcNow,
            Fingerprint = "sample",
            Source = source,
            Destination = destination,
            Actions = actions,
            Warnings = ["Built-in test hosts. Apply does not write to a real server."],
            TransactionNote = "On a real server these statements run in one transaction, except sequence advances.",
            BackupNote = "Read the script before applying it on a real destination.",
        };
    }

    public static RepairExecutionReport Applied(RepairPlan plan, ApplyRequest request)
    {
        if (!request.Approve)
            throw new InvalidOperationException("Repair was not approved. No destination changes were made.");
        if (!string.Equals(request.ConfirmationDatabase.Trim(), plan.Destination.Database, StringComparison.Ordinal))
            throw new InvalidOperationException("Type the destination database name exactly to confirm the target. No changes were made.");
        var chosen = plan.Actions.Where(item => request.ActionIds.Contains(item.Id)).ToList();
        return new RepairExecutionReport
        {
            StartedAt = DateTimeOffset.UtcNow,
            EndedAt = DateTimeOffset.UtcNow,
            Summary = "Sample only. " + chosen.Count + " action(s) were accepted and nothing was written to a server.",
            Outcomes = chosen.Select(item => new ActionOutcome { ActionId = item.Id, Title = item.Title, Status = "sample", Inserted = item.Kind == RepairKind.InsertMissingRows ? 1 : 0 }).ToList(),
            Notes = ["Built-in test hosts do not connect to PostgreSQL."],
        };
    }

    private static Finding Match(string type, string schema, string name, string? parent = null) => new()
    {
        ObjectType = type, Schema = schema, Name = name, Parent = parent,
        ObjectId = type + "|" + schema + "." + name, Kind = FindingKind.Matching, Repairable = false,
    };

    private static RepairAction Action(string id, RepairKind kind, string title, string sql, string schema, string? table, bool selected) => new()
    {
        Id = id, Kind = kind, Title = title, SqlPreview = sql,
        ObjectId = id, TableSchema = schema, TableName = table,
        ApplySupported = true, SelectedByDefault = selected,
    };

    private static RepairAction InsertAccount()
    {
        var path = Path.Combine(Path.GetTempPath(), "pgcompare-sample");
        Directory.CreateDirectory(path);
        var file = Path.Combine(path, "account.jsonl");
        var row = new DataComparer.SpillRow
        {
            Kind = "missing",
            KeyDisplay = "id=2",
            Keys = [new DataComparer.SpillKey { Name = "id", Canonical = "2" }],
            Columns =
            [
                new ColumnDiff { Column = "id", Source = "2" },
                new ColumnDiff { Column = "customer_id", Source = "3" },
                new ColumnDiff { Column = "balance", Source = "5.50" },
            ],
        };
        File.WriteAllText(file, JsonSerializer.Serialize(row));
        return new RepairAction
        {
            Id = "insert:app.account",
            Kind = RepairKind.InsertMissingRows,
            Title = "Insert 1 missing row into app.account",
            SqlPreview = "INSERT INTO app.account (id, customer_id, balance) VALUES (2, 3, 5.50);",
            ObjectId = "insert:app.account",
            TableSchema = "app",
            TableName = "account",
            EstimatedRows = 1,
            ApplySupported = true,
            SelectedByDefault = true,
            SpillFile = file,
        };
    }
}
