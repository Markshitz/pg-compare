using System.Text.RegularExpressions;

namespace PgCompare.Engine;

public sealed class RepairBuildOptions
{
    public bool OfferChangedRowUpdates { get; init; }
    public bool OfferSequenceAdvances { get; init; }
}

public static class RepairPlanner
{
    public const string TransactionNote =
        "Each selected action commits on its own. A failure leaves earlier actions committed and later actions unapplied. " +
        "Missing-row inserts for one table share one transaction: a statement error rolls that row back to a savepoint, and the table's successful rows commit with the action. " +
        "Indexes and constraints are separate actions. " +
        "Changed-row updates, when explicitly enabled, use optimistic checks. " +
        "Sequence advances run in autocommit after the data transaction because setval is not undone by ROLLBACK. " +
        "A plan that includes a sequence advance is not fully rollback-safe.";

    public const string BackupNote =
        "Take a destination backup or snapshot you can restore before applying fixes. PG Compare does not take one for you. " +
        "The source database is never modified. Destination-only rows are not deleted, objects are not dropped, tables are not truncated, " +
        "column types are not changed, triggers and row-level security stay in force, and extensions are not installed.";

    public static RepairPlan Build(
        SchemaCompareResult schema,
        DataCompareResult? data,
        DatabaseInventory sourceInventory,
        DatabaseInventory destinationInventory,
        CompareScope scope,
        RepairBuildOptions options)
    {
        var actions = new List<RepairAction>();
        var warnings = new List<string>
        {
            TransactionNote,
            BackupNote,
            "Additive changes still take locks. ADD COLUMN and CREATE INDEX without CONCURRENTLY can block writers. Validation of a new constraint can fail if destination rows do not satisfy it.",
            "Inserts leave destination triggers enabled. A trigger can modify other tables, reject the row, or hide the effect of the insert.",
        };
        if (schema.Findings.Any(item => item.Kind is FindingKind.Failed or FindingKind.Unsupported))
            warnings.Add("Unsupported or failed objects are excluded from repair. The comparison is not fully matched.");

        foreach (var finding in schema.Findings.Where(item => item.Kind == FindingKind.MissingOnDestination && item.ObjectType == "schema" && item.Repairable))
        {
            actions.Add(ActionOf("schema:" + finding.Schema, RepairKind.CreateSchema, finding.ObjectId,
                "Create schema " + finding.Schema,
                "CREATE SCHEMA " + Ident.Quote(finding.Schema) + ";",
                selected: true, supported: true));
        }

        var createdTables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in schema.Findings.Where(item => item.Kind == FindingKind.MissingOnDestination && item.ObjectType == "table" && item.Repairable))
        {
            var table = sourceInventory.Tables.FirstOrDefault(item => scope.Map(item.Schema) == finding.Schema && item.Name == finding.Name && item.IsOrdinaryTable);
            if (table is null)
            {
                actions.Add(Blocked("table:" + finding.Schema + "." + finding.Name, RepairKind.CreateTable, finding.ObjectId,
                    "Create table " + finding.Schema + "." + finding.Name, "The table is not an ordinary base table.", []));
                continue;
            }
            var blockReason = CreateTableBlockReason(table, destinationInventory);
            if (blockReason is not null)
            {
                actions.Add(Blocked("table:" + finding.Schema + "." + finding.Name, RepairKind.CreateTable, finding.ObjectId,
                    "Create table " + finding.Schema + "." + finding.Name, blockReason, []));
                continue;
            }
            var constraints = sourceInventory.Constraints.Where(item => item.Schema == table.Schema && item.Table == table.Name && item.Type is 'p' or 'u' or 'c').ToList();
            var sql = CreateTableSql(table, finding.Schema, constraints);
            var id = TableId(finding.Schema, finding.Name);
            createdTables.Add(id);
            var depends = new List<string>();
            if (actions.Any(item => item.Id == "schema:" + finding.Schema)) depends.Add("schema:" + finding.Schema);
            var created = ActionOf("table:" + id, RepairKind.CreateTable, finding.ObjectId,
                "Create table " + id, sql, true, true, depends,
                ["Creates the table without foreign keys. Foreign keys are later actions so rows can load in dependency order.",
                 "ACCESS EXCLUSIVE is not required on a brand-new table, but the create waits on any lock of the schema."]);
            created.TableSchema = finding.Schema;
            created.TableName = finding.Name;
            actions.Add(created);
        }

        foreach (var finding in schema.Findings.Where(item => item.Kind == FindingKind.MissingOnDestination && item.ObjectType == "column" && item.Repairable))
        {
            var id = TableId(finding.Schema, finding.Parent ?? "");
            if (createdTables.Contains(id)) continue;
            // ADD COLUMN works on ordinary and partitioned tables, not on views, materialized views, foreign tables or partitions.
            if (!destinationInventory.Tables.Any(item => item.Schema == finding.Schema && item.Name == finding.Parent && (item.IsOrdinaryTable || item.IsPartitioned))) continue;
            var table = sourceInventory.Tables.FirstOrDefault(item => scope.Map(item.Schema) == finding.Schema && item.Name == finding.Parent);
            var column = table?.Columns.FirstOrDefault(item => item.Name == finding.Name);
            if (table is null || column is null)
            {
                actions.Add(Blocked("column:" + id + "." + finding.Name, RepairKind.AddColumn, finding.ObjectId, "Add column " + finding.Name, "Column metadata is unavailable.", []));
                continue;
            }
            var nonemptyRisk = column.NotNull && string.IsNullOrEmpty(column.Generated) && column.Identity == "" && string.IsNullOrWhiteSpace(column.DefaultExpression);
            var sql = "ALTER TABLE " + Ident.Qualify(finding.Schema, table.Name) + " ADD COLUMN " + ColumnSql(column) + ";";
            var action = ActionOf("column:" + id + "." + column.Name, RepairKind.AddColumn, finding.ObjectId,
                "Add column " + id + "." + column.Name, sql, !nonemptyRisk, !nonemptyRisk, [],
                ["ADD COLUMN takes ACCESS EXCLUSIVE on the destination table.",
                 nonemptyRisk ? "NOT NULL without a default or identity is blocked until you confirm the destination table is empty. PG Compare will not rewrite existing rows to invent values." : "A constant default on PostgreSQL 11+ usually avoids a table rewrite, but the lock remains."]);
            if (nonemptyRisk)
            {
                action.BlockReason = "Refusing to add a NOT NULL column without a default while existing destination rows may be present. Empty-table safety is not assumed.";
                action.ApplySupported = false;
                action.SelectedByDefault = false;
            }
            action.TableSchema = finding.Schema;
            action.TableName = table.Name;
            actions.Add(action);
        }

        if (data is not null)
        {
            var insertTables = new List<string>();
            foreach (var table in data.Tables.Where(item => item.MissingOnDestination > 0))
            {
                var id = TableId(table.MappedSchema, table.Table);
                var dependencies = new List<string>();
                if (createdTables.Contains(id)) dependencies.Add("table:" + id);
                dependencies.AddRange(actions.Where(item => item.Id.StartsWith("column:" + id + ".", StringComparison.Ordinal) && item.ApplySupported).Select(item => item.Id));
                if (!table.RepairAllowed || string.IsNullOrEmpty(table.SpillFile))
                {
                    actions.Add(Blocked("insert:" + id, RepairKind.InsertMissingRows, "data|" + id,
                        "Insert missing rows into " + id,
                        table.RepairAllowed
                            ? "No spill file was produced for this table."
                            : "Automatic insert is disabled. " + string.Join(" ", table.Notes.Take(3)),
                        dependencies));
                    continue;
                }
                insertTables.Add(id);
                var insert = ActionOf("insert:" + id, RepairKind.InsertMissingRows, "data|" + id,
                    "Insert " + table.MissingOnDestination + " missing row(s) into " + id,
                    "INSERT INTO " + Ident.Qualify(table.MappedSchema, table.Table) + " (...) VALUES (...); -- " + table.MissingOnDestination + " parameterized row(s), re-read from the source at apply time",
                    true, true, dependencies,
                    ["Each row is re-read from the source and rechecked on the destination before insert.",
                     "Unique conflicts are recorded and not swallowed with ON CONFLICT DO NOTHING.",
                     "Generated columns are omitted. GENERATED ALWAYS identity values use OVERRIDING SYSTEM VALUE.",
                     "Triggers stay enabled."]);
                insert.EstimatedRows = table.MissingOnDestination;
                insert.SpillFile = table.SpillFile;
                insert.TableSchema = table.MappedSchema;
                insert.TableName = table.Table;
                actions.Add(insert);
            }

            var fkEdges = new List<(string Dependent, string DependsOn)>();
            foreach (var fk in sourceInventory.Constraints.Where(item => item.Type == 'f' && item.ReferencedTable is not null))
            {
                var child = TableId(scope.Map(fk.Schema), fk.Table);
                var parent = TableId(scope.Map(fk.ReferencedSchema ?? fk.Schema), fk.ReferencedTable!);
                if (child == parent || !insertTables.Contains(child) || !insertTables.Contains(parent)) continue;
                fkEdges.Add(("insert:" + child, "insert:" + parent));
            }
            DependencyOrder.Sort(insertTables.Select(id => "insert:" + id), fkEdges, out var cyclic);
            if (cyclic.Count > 0)
            {
                warnings.Add("Foreign-key cycles block automatic inserts for: " + string.Join(", ", cyclic) + ". Most foreign keys are not deferrable, so PG Compare will not guess an insert order. Self-referential keys are included in this rule.");
                foreach (var action in actions.Where(item => cyclic.Contains(item.Id)))
                {
                    action.ApplySupported = false;
                    action.SelectedByDefault = false;
                    action.BlockReason = "Blocked by a foreign-key cycle. Insert these rows yourself, or make the constraints deferrable outside this release.";
                }
            }

            // Order the tables that are not part of a cycle, even when another part of the schema has one.
            foreach (var edge in fkEdges.Where(item => !cyclic.Contains(item.Dependent) && !cyclic.Contains(item.DependsOn)))
            {
                var child = actions.First(item => item.Id == edge.Dependent);
                if (!child.DependsOn.Contains(edge.DependsOn)) child.DependsOn.Add(edge.DependsOn);
            }

            if (options.OfferChangedRowUpdates)
            {
                warnings.Add("Changed-row updates are opt-in. Each update writes source values read at apply time only when every compared destination column still matches the value observed during comparison. Stale rows are reported and skipped.");
                foreach (var table in data.Tables.Where(item => item.Changed > 0 && item.RepairAllowed && !string.IsNullOrEmpty(item.SpillFile)))
                {
                    var id = TableId(table.MappedSchema, table.Table);
                    var update = ActionOf("update:" + id, RepairKind.UpdateChangedRows, "data|" + id,
                        "Update " + table.Changed + " changed row(s) in " + id,
                        "UPDATE " + Ident.Qualify(table.MappedSchema, table.Table) + " SET ... WHERE key = ... AND destination values still match the comparison;",
                        selected: false, supported: true, depends: [],
                        warnings: ["Optimistic concurrency: a concurrent destination edit becomes a stale row, not an overwrite."]);
                    update.EstimatedRows = table.Changed;
                    update.SpillFile = table.SpillFile;
                    update.TableSchema = table.MappedSchema;
                    update.TableName = table.Table;
                    actions.Add(update);
                }
            }
            else if (data.Tables.Any(item => item.Changed > 0))
            {
                warnings.Add("Changed rows are report-only until you explicitly enable optimistic updates and rebuild the plan.");
            }
        }

        // An index or constraint can only be added to a table that exists on the destination or that this plan creates.
        bool ParentAvailable(string parentSchema, string? parentTable) =>
            createdTables.Contains(TableId(parentSchema, parentTable ?? "")) ||
            destinationInventory.Tables.Any(item => item.Schema == parentSchema && item.Name == parentTable);

        foreach (var finding in schema.Findings.Where(item => item.Kind == FindingKind.MissingOnDestination && item.ObjectType == "index" && item.Repairable))
        {
            if (!ParentAvailable(finding.Schema, finding.Parent)) continue;
            var index = sourceInventory.Indexes.FirstOrDefault(item => scope.Map(item.Schema) == finding.Schema && item.Table == finding.Parent && item.Name == finding.Name);
            var sql = index is null ? finding.SourceDefinition ?? "" : Ident.RewriteSchema(index.Definition, index.Schema, finding.Schema);
            var supported = index is not null && (index.Schema == finding.Schema || sql.Contains(Ident.Quote(finding.Schema) + ".", StringComparison.Ordinal) || sql.Contains(finding.Schema + ".", StringComparison.Ordinal));
            var id = TableId(finding.Schema, finding.Parent ?? "");
            var depends = new List<string>();
            if (createdTables.Contains(id)) depends.Add("table:" + id);
            var indexAction = supported
                ? ActionOf("index:" + finding.Schema + "." + finding.Name, RepairKind.CreateIndex, finding.ObjectId, "Create index " + finding.Name, sql + ";", true, true, depends,
                    ["CREATE INDEX without CONCURRENTLY locks writes on the table for the duration of the build. It can run inside a transaction."])
                : Blocked("index:" + finding.Schema + "." + finding.Name, RepairKind.CreateIndex, finding.ObjectId, "Create index " + finding.Name, "Index definition could not be rewritten safely for the schema map.", depends);
            indexAction.TableSchema = finding.Schema;
            indexAction.TableName = finding.Parent;
            actions.Add(indexAction);
        }

        var foreignKeyActions = new List<(RepairAction Action, ConstraintInfo Constraint)>();
        foreach (var finding in schema.Findings.Where(item => item.Kind == FindingKind.MissingOnDestination && item.ObjectType == "constraint" && item.Repairable))
        {
            var constraint = sourceInventory.Constraints.FirstOrDefault(item => scope.Map(item.Schema) == finding.Schema && item.Table == finding.Parent && item.Name == finding.Name);
            if (constraint is null) continue;
            if (!ParentAvailable(finding.Schema, constraint.Table)) continue;
            if (createdTables.Contains(TableId(finding.Schema, constraint.Table)) && constraint.Type is 'p' or 'u' or 'c') continue;
            var sql = "ALTER TABLE " + Ident.Qualify(finding.Schema, constraint.Table) + " ADD CONSTRAINT " + Ident.Quote(constraint.Name) + " " + Ident.RewriteSchema(constraint.Definition, constraint.Schema, finding.Schema) + ";";
            var depends = new List<string>();
            var tableKey = TableId(finding.Schema, constraint.Table);
            if (createdTables.Contains(tableKey)) depends.Add("table:" + tableKey);
            var constraintAction = ActionOf("constraint:" + finding.Schema + "." + constraint.Table + "." + constraint.Name, RepairKind.AddConstraint, finding.ObjectId,
                "Add " + ConstraintLabel(constraint.Type) + " " + constraint.Name,
                sql, true, true, depends,
                ["Adding a constraint locks the table and validates existing rows. It does not disable other constraints."]);
            constraintAction.TableSchema = finding.Schema;
            constraintAction.TableName = constraint.Table;
            actions.Add(constraintAction);
            if (constraint.Type == 'f') foreignKeyActions.Add((constraintAction, constraint));
        }

        // A foreign key needs the key it points at: a primary key or unique constraint that this plan adds, and the
        // referenced table when this plan creates it. Without these edges the order would depend on the constraint names.
        foreach (var (fkAction, fk) in foreignKeyActions)
        {
            var referencedSchema = fk.ReferencedSchema ?? fk.Schema;
            var referencedTable = TableId(scope.Map(referencedSchema), fk.ReferencedTable ?? "");
            if (createdTables.Contains(referencedTable) && !fkAction.DependsOn.Contains("table:" + referencedTable))
                fkAction.DependsOn.Add("table:" + referencedTable);
            foreach (var key in sourceInventory.Constraints.Where(item => item.Schema == referencedSchema && item.Table == fk.ReferencedTable && item.Type is 'p' or 'u'))
            {
                var keyId = "constraint:" + scope.Map(key.Schema) + "." + key.Table + "." + key.Name;
                if (actions.Any(item => item.Id == keyId) && !fkAction.DependsOn.Contains(keyId)) fkAction.DependsOn.Add(keyId);
            }
        }

        if (options.OfferSequenceAdvances)
        {
            warnings.Add("Sequence advances never lower a sequence. They use GREATEST(current, MAX(column)) and run outside the data transaction because setval is not rolled back.");
            foreach (var sequence in sourceInventory.Sequences.Where(item => item.OwnedTable is not null && item.OwnedColumn is not null && scope.Schemas.Contains(item.Schema)))
            {
                var dest = destinationInventory.Sequences.FirstOrDefault(item => item.Schema == scope.Map(sequence.Schema) && item.Name == sequence.Name);
                if (dest is null) continue;
                if ((sequence.Increment ?? "1").StartsWith('-')) continue;   // descending sequences are left alone
                var qualified = Ident.Qualify(scope.Map(sequence.Schema), sequence.Name);
                var table = Ident.Qualify(scope.Map(sequence.OwnedSchema ?? sequence.Schema), sequence.OwnedTable!);
                var column = Ident.Quote(sequence.OwnedColumn!);
                // The sequence name is quoted inside the regclass literal, and an empty table leaves the sequence alone
                // (the old COALESCE(..., 1) skipped the first value of a fresh sequence).
                var sql = "SELECT setval(" + SqlText.QuoteLiteral(qualified) + "::regclass, GREATEST((SELECT last_value FROM " + qualified + "), s.m), true) FROM (SELECT MAX(" + column + ") AS m FROM " + table + ") s WHERE s.m IS NOT NULL;";
                actions.Add(ActionOf("sequence:" + scope.Map(sequence.Schema) + "." + sequence.Name, RepairKind.AdvanceSequence, "sequence|" + sequence.Name,
                    "Advance sequence " + sequence.Name + " up to the destination max (never lower it)",
                    sql, selected: false, supported: true,
                    warnings: ["Not rollback-safe. Skipped entirely if the sequence would need to move downward."]));
            }
        }
        else
        {
            warnings.Add("Sequence current values are report-only. This plan does not call setval.");
        }

        return new RepairPlan
        {
            PlanId = Guid.NewGuid().ToString("n"),
            CreatedAt = DateTimeOffset.UtcNow,
            Fingerprint = schema.Fingerprint,
            Source = schema.Source,
            Destination = schema.Destination,
            Actions = actions,
            Warnings = warnings,
            Blockers = actions.Where(item => !item.ApplySupported).Select(item => item.Title + ": " + item.BlockReason).ToList(),
            TransactionNote = TransactionNote,
            BackupNote = BackupNote,
            SequenceChangesAreRollbackSafe = false,
        };
    }

    private static string CreateTableSql(TableInfo table, string destinationSchema, List<ConstraintInfo> constraints)
    {
        var parts = table.Columns.OrderBy(column => column.Position).Select(ColumnSql).ToList();
        foreach (var constraint in constraints.OrderBy(item => item.Name, StringComparer.Ordinal))
            parts.Add("CONSTRAINT " + Ident.Quote(constraint.Name) + " " + constraint.Definition);
        return "CREATE " + (table.Persistence == 'u' ? "UNLOGGED " : "") + "TABLE " + Ident.Qualify(destinationSchema, table.Name) + " (\n  " + string.Join(",\n  ", parts) + "\n);";
    }

    private static string ColumnSql(ColumnInfo column)
    {
        var text = Ident.Quote(column.Name) + " " + column.FormattedType;
        if (column.NonDefaultCollation && !string.IsNullOrEmpty(column.Collation)) text += " COLLATE " + Ident.Quote(column.Collation);
        if (column.Generated is "s" or "v")
            return text + " GENERATED ALWAYS AS (" + column.DefaultExpression + ") " + (column.Generated == "s" ? "STORED" : "VIRTUAL");
        if (column.Identity == "a") text += " GENERATED ALWAYS AS IDENTITY";
        else if (column.Identity == "d") text += " GENERATED BY DEFAULT AS IDENTITY";
        else if (!string.IsNullOrWhiteSpace(column.DefaultExpression)) text += " DEFAULT " + column.DefaultExpression;
        if (column.NotNull && column.Generated != "s") text += " NOT NULL";
        return text;
    }

    private static string ConstraintLabel(char type) => type switch
    {
        'p' => "primary key",
        'u' => "unique constraint",
        'f' => "foreign key",
        'c' => "check constraint",
        _ => "constraint",
    };

    private static readonly Regex NextvalCall = new(@"nextval\('(?<name>(?:[^']|'')+)'::regclass\)", RegexOptions.Compiled);

    // CREATE TABLE copies column defaults and types verbatim, and repair never creates sequences or enum types. When the
    // destination demonstrably lacks one of them the statement would fail, so the action is blocked with a clear reason.
    // Only schemas that were read from the destination can be judged.
    private static string? CreateTableBlockReason(TableInfo table, DatabaseInventory destination)
    {
        foreach (var column in table.Columns)
        {
            foreach (Match call in NextvalCall.Matches(column.DefaultExpression ?? ""))
            {
                var name = call.Groups["name"].Value.Replace("''", "'").Replace("\"", "");
                var dot = name.IndexOf('.');
                if (dot > 0 && destination.Schemas.Contains(name[..dot]) && !destination.Sequences.Any(item => name == item.Schema + "." + item.Name))
                    return "Column " + column.Name + " defaults to nextval of sequence " + name + ", which does not exist on the destination. Repair does not create sequences. Create it first, then compare again.";
            }
            if (column.TypeType == 'e')
            {
                var type = column.FormattedType.Replace("\"", "");
                var dot = type.IndexOf('.');
                if (dot > 0 && destination.Schemas.Contains(type[..dot]) && !destination.Enums.Any(item => type == item.Schema + "." + item.Name))
                    return "Column " + column.Name + " uses enum type " + column.FormattedType + ", which does not exist on the destination. Repair does not create types. Create it first, then compare again.";
            }
        }
        return null;
    }

    private static string TableId(string schema, string table) => schema + "." + table;

    private static RepairAction ActionOf(string id, RepairKind kind, string objectId, string title, string sql, bool selected, bool supported, List<string>? depends = null, List<string>? warnings = null) => new()
    {
        Id = id,
        Kind = kind,
        ObjectId = objectId,
        Title = title,
        SqlPreview = sql,
        SelectedByDefault = selected,
        ApplySupported = supported,
        DependsOn = depends ?? [],
        Warnings = warnings ?? [],
    };

    private static RepairAction Blocked(string id, RepairKind kind, string objectId, string title, string reason, List<string> depends) => new()
    {
        Id = id,
        Kind = kind,
        ObjectId = objectId,
        Title = title,
        SqlPreview = "-- not applied: " + reason,
        ApplySupported = false,
        SelectedByDefault = false,
        BlockReason = reason,
        DependsOn = depends,
    };
}
