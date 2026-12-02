using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace PgCompare.Engine;

public static class DataComparer
{
    public const string ConsistencyNote =
        "Each database is read in its own repeatable-read, read-only transaction. " +
        "Snapshots on separate servers are independent and do not represent one global moment. " +
        "This release uses one worker per database, so no multi-worker snapshot export is required. " +
        "Live writes can still make the two snapshots differ. Cutover verification needs quiesced writes or an external replication checkpoint. " +
        "A long-running snapshot can delay vacuum cleanup of dead row versions. " +
        "An interrupted comparison is not resumed under a later snapshot.";

    public static async Task<DataCompareResult> CompareAsync(
        PgSession source,
        PgSession destination,
        DatabaseInventory sourceInventory,
        DatabaseInventory destinationInventory,
        CompareScope scope,
        DataCompareOptions options,
        string spillDirectory,
        IProgress<EngineProgress>? progress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(spillDirectory);
        var results = new List<TableDataResult>();
        var warnings = new List<string> { ConsistencyNote };
        if (options.Mode == DataCompareMode.Quick)
            warnings.Add(options.QuickFingerprints
                ? "Quick check uses counts and chunk fingerprints. A fingerprint match does not prove exact equality."
                : "Quick check uses counts only. Equal counts do not prove exact equality.");
        warnings.Add("NULL and empty text are different. Text is not trimmed or case-folded. JSON is not reordered by PG Compare; jsonb uses PostgreSQL's own jsonb text, and json uses the stored text. " +
                     "numeric text keeps scale, so 1.0 and 1.00 differ. Finite floats are compared by their binary send value; -0 equals 0 and all NaNs are equal, matching PostgreSQL. " +
                     "Text, json, jsonb, bytea and array values larger than 64 KiB are compared by SHA-256 digest, so previews and exported rows show the digest and not the value.");

        var tables = sourceInventory.Tables
            .Where(table => scope.Schemas.Contains(table.Schema) && scope.IncludesTable(table.Schema, table.Name))
            .OrderBy(table => table.Schema, StringComparer.Ordinal)
            .ThenBy(table => table.Name, StringComparer.Ordinal)
            .ToList();
        var destByName = destinationInventory.Tables.ToDictionary(table => table.Schema + "\u001f" + table.Name);
        var index = 0;
        foreach (var table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            progress?.Report(new EngineProgress
            {
                Phase = "Data compare",
                Detail = table.Schema + "." + table.Name,
                Completed = index - 1,
                Total = tables.Count,
                ElapsedMs = clock.ElapsedMilliseconds,
            });
            var mapped = scope.Map(table.Schema);
            destByName.TryGetValue(mapped + "\u001f" + table.Name, out var destinationTable);
            var selection = scope.Tables.FirstOrDefault(item => item.Schema == table.Schema && item.Table == table.Name);
            results.Add(await CompareTableAsync(
                source, destination, sourceInventory, destinationInventory, table, destinationTable, mapped, selection, options, spillDirectory, cancellationToken));
        }

        foreach (var table in destinationInventory.Tables.Where(table =>
                     scope.Schemas.Select(scope.Map).Contains(table.Schema) &&
                     scope.IncludesTable(Inverse(scope, table.Schema), table.Name) &&
                     results.All(item => !(item.MappedSchema == table.Schema && item.Table == table.Name))))
        {
            results.Add(new TableDataResult
            {
                Schema = Inverse(scope, table.Schema),
                MappedSchema = table.Schema,
                Table = table.Name,
                Completeness = Completeness.Partial,
                RepairAllowed = false,
                Notes = ["Table exists only on the destination. Rows were not compared and nothing will be deleted."],
                DestinationCount = await TryCountAsync(destination.Connection, table.Schema, table.Name, cancellationToken),
            });
        }

        var fully = results.Count > 0 && results.All(IsFullyMatched) && options.Mode == DataCompareMode.Exact;
        var verdict = fully
            ? "Exact comparison found no row differences in the selected tables."
            : options.Mode == DataCompareMode.Quick
                ? "Quick check cannot establish exact equality."
                : "Data comparison is not fully matched. See per-table completeness, unsupported objects, and row differences.";
        progress?.Report(new EngineProgress { Phase = "Data compare", Detail = "Complete", Completed = tables.Count, Total = tables.Count, ElapsedMs = clock.ElapsedMilliseconds });
        return new DataCompareResult
        {
            StartedAt = started,
            EndedAt = DateTimeOffset.UtcNow,
            Mode = options.Mode,
            Source = source.Identity,
            Destination = destination.Identity,
            ConsistencyNote = ConsistencyNote,
            FullyMatched = fully,
            Verdict = verdict,
            Tables = results,
            Warnings = warnings,
            Options = options,
        };
    }

    private static bool IsFullyMatched(TableDataResult table) =>
        table.Completeness == Completeness.Complete
        && !table.QuickDoesNotProveEquality
        && table.MissingOnDestination == 0
        && table.DestinationOnly == 0
        && table.Changed == 0
        && table.ExcludedColumns.Count == 0
        && table.Error is null;

    private static async Task<TableDataResult> CompareTableAsync(
        PgSession source,
        PgSession destination,
        DatabaseInventory sourceInventory,
        DatabaseInventory destinationInventory,
        TableInfo table,
        TableInfo? destinationTable,
        string mappedSchema,
        TableSelection? selection,
        DataCompareOptions options,
        string spillDirectory,
        CancellationToken cancellationToken)
    {
        var result = new TableDataResult
        {
            Schema = table.Schema,
            MappedSchema = mappedSchema,
            Table = table.Name,
            QuickDoesNotProveEquality = options.Mode == DataCompareMode.Quick,
        };
        if (table.IsPartitioned || table.IsPartition || table.Kind == 'p')
        {
            result.Completeness = Completeness.Blocked;
            result.Notes.Add("Partitioned tables and partitions are unsupported for data comparison in this release so rows are not counted twice.");
            return result;
        }
        if (table.IsForeign || table.Kind == 'f')
        {
            result.Completeness = Completeness.Blocked;
            result.Notes.Add("Foreign tables are unsupported for data comparison.");
            return result;
        }
        if (table.Kind is 'v' or 'm')
        {
            // A plain view holds no data, so it cannot stop a schema from being fully matched. Materialized view
            // contents are not compared, so those stay blocked.
            result.Completeness = table.Kind == 'v' ? Completeness.Complete : Completeness.Blocked;
            result.Notes.Add(table.Kind == 'm'
                ? "Materialized view contents are not compared in this release."
                : "Views are not data-compared; compare the underlying tables.");
            return result;
        }
        if (!table.IsOrdinaryTable)
        {
            result.Completeness = Completeness.Blocked;
            result.Notes.Add($"Relation kind '{table.Kind}' is not an ordinary table.");
            return result;
        }
        if (destinationTable is null)
        {
            result.Completeness = Completeness.Partial;
            result.SourceCount = await TryCountAsync(source.Connection, table.Schema, table.Name, cancellationToken);
            result.MissingOnDestination = result.SourceCount ?? 0;
            result.Notes.Add("Destination table is missing. Row repair runs only after the table is created and a new comparison sees it.");
            return result;
        }
        if (!table.SelectGranted || !destinationTable.SelectGranted)
        {
            result.Completeness = Completeness.Failed;
            result.Error = "SELECT is not granted on both sides. Inaccessible rows are not treated as a match.";
            return result;
        }
        if (RlsLimits(table, source.Identity) || RlsLimits(destinationTable, destination.Identity))
        {
            result.Notes.Add("Row-level security can hide rows from this role. Counts and diffs describe only visible rows and are incomplete.");
            result.Completeness = Completeness.Partial;
        }

        var incompatible = ColumnCompatibility(table, destinationTable, result);
        if (options.Mode == DataCompareMode.Quick)
        {
            result.SourceCount = await TryCountAsync(source.Connection, table.Schema, table.Name, cancellationToken);
            result.DestinationCount = await TryCountAsync(destination.Connection, mappedSchema, table.Name, cancellationToken);
            if (options.QuickFingerprints && result.Completeness != Completeness.Failed)
            {
                try
                {
                    await FingerprintAsync(source, destination, table, destinationTable, mappedSchema, result, options, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Notes.Add("Chunk fingerprints failed for this table: " + PgErrors.Describe(ex));
                    await RecoverReadTransactionAsync(source.Connection);
                    await RecoverReadTransactionAsync(destination.Connection);
                }
            }
            if (result.Completeness == Completeness.Complete)
                result.Completeness = Completeness.Partial;
            result.Notes.Add("Quick check does not prove that row contents are equal.");
            return result;
        }

        if (incompatible)
        {
            result.Completeness = Completeness.Blocked;
            result.SourceCount = await TryCountAsync(source.Connection, table.Schema, table.Name, cancellationToken);
            result.DestinationCount = await TryCountAsync(destination.Connection, mappedSchema, table.Name, cancellationToken);
            return result;
        }

        var key = ChooseKey(table, destinationTable, sourceInventory, destinationInventory, mappedSchema, selection, result);
        if (key is null)
        {
            result.Completeness = Completeness.Blocked;
            result.SourceCount = await TryCountAsync(source.Connection, table.Schema, table.Name, cancellationToken);
            result.DestinationCount = await TryCountAsync(destination.Connection, mappedSchema, table.Name, cancellationToken);
            return result;
        }
        result.KeyDescription = key.Description;
        result.RepairAllowed = key.RepairAllowed && result.Completeness != Completeness.Partial;

        try
        {
            await StreamMergeAsync(source.Connection, destination.Connection, table, mappedSchema, key, result, options, spillDirectory, cancellationToken);
            if (result.Completeness == Completeness.Complete && (result.ExcludedColumns.Count > 0 || result.Notes.Any(note => note.Contains("Row-level security", StringComparison.Ordinal))))
                result.Completeness = Completeness.Partial;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Completeness = Completeness.Failed;
            result.Error = PgErrors.Describe(ex);
            result.RepairAllowed = false;
            await RecoverReadTransactionAsync(source.Connection);
            await RecoverReadTransactionAsync(destination.Connection);
            result.Notes.Add("The read transaction was restarted after this failure. Later tables are a new snapshot, not the original one.");
        }
        return result;
    }

    private static bool ColumnCompatibility(TableInfo source, TableInfo destination, TableDataResult result)
    {
        var destColumns = destination.Columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
        foreach (var column in source.Columns)
        {
            if (!destColumns.TryGetValue(column.Name, out var other))
            {
                result.ExcludedColumns.Add(column.Name + " (missing on destination)");
                result.Notes.Add($"Column {column.Name} is missing on the destination, so exact equality cannot include it.");
                continue;
            }
            if (!string.Equals(column.FormattedType, other.FormattedType, StringComparison.Ordinal) || column.TypeName != other.TypeName)
            {
                result.ExcludedColumns.Add(column.Name + " (type " + column.FormattedType + " vs " + other.FormattedType + ")");
                result.Notes.Add($"Column {column.Name} types differ. It is excluded. Exact comparison of this table cannot be fully matched.");
            }
        }
        foreach (var column in destination.Columns.Where(column => source.Columns.All(item => item.Name != column.Name)))
            result.ExcludedColumns.Add(column.Name + " (destination only)");
        if (result.ExcludedColumns.Count > 0 && result.Completeness != Completeness.Failed)
            result.Completeness = Completeness.Partial;
        return false;
    }

    private sealed class KeyPlan
    {
        public List<ColumnInfo> KeyColumns { get; init; } = [];
        public List<ColumnInfo> ValueColumns { get; init; } = [];
        public SortKind[] KeyKinds { get; init; } = [];
        public string Description { get; init; } = "";
        public bool RepairAllowed { get; init; }
        public bool Diagnostic { get; init; }
        public string SourceSelect { get; init; } = "";
        public string DestinationSelect { get; init; } = "";
    }

    private static KeyPlan? ChooseKey(
        TableInfo source,
        TableInfo destination,
        DatabaseInventory sourceInventory,
        DatabaseInventory destinationInventory,
        string mappedSchema,
        TableSelection? selection,
        TableDataResult result)
    {
        var comparable = new List<ColumnInfo>();
        foreach (var column in source.Columns)
        {
            var other = destination.Columns.FirstOrDefault(item => item.Name == column.Name);
            if (other is null || column.FormattedType != other.FormattedType) continue;
            if (!Canonical.TryExpression(column, out _, out var reason))
            {
                result.ExcludedColumns.Add(column.Name + " (" + reason + ")");
                result.Notes.Add(column.Name + ": " + reason);
                result.Completeness = Completeness.Partial;
                continue;
            }
            comparable.Add(column);
            result.ComparedColumns.Add(column.Name);
        }
        if (comparable.Count == 0)
        {
            result.Notes.Add("No supported columns remain to compare.");
            result.Completeness = Completeness.Blocked;
            return null;
        }

        List<ColumnInfo>? keyColumns = null;
        var description = "";
        var repair = false;
        if (selection?.KeyColumns.Count > 0)
        {
            keyColumns = ResolveColumns(source, selection.KeyColumns);
            if (keyColumns is null)
            {
                result.Notes.Add("The selected key columns do not all exist on the source table.");
                result.Completeness = Completeness.Blocked;
                return null;
            }
            if (!KeyIsValid(source, destination, sourceInventory, destinationInventory, mappedSchema, keyColumns, out var reason))
            {
                result.Notes.Add("Selected key is not a validated, non-null unique key on both sides: " + reason);
                result.Completeness = Completeness.Blocked;
                result.RepairAllowed = false;
                return null;
            }
            description = "Explicit unique key (" + string.Join(", ", keyColumns.Select(column => column.Name)) + ")";
            repair = true;
        }
        else
        {
            var pk = sourceInventory.Constraints.FirstOrDefault(item => item.Schema == source.Schema && item.Table == source.Name && item.Type == 'p' && item.Validated);
            var destPk = destinationInventory.Constraints.FirstOrDefault(item => item.Schema == mappedSchema && item.Table == destination.Name && item.Type == 'p' && item.Validated);
            if (pk is not null && destPk is not null)
            {
                keyColumns = ResolveColumns(source, pk.Columns);
                var destKey = ResolveColumns(destination, destPk.Columns);
                if (keyColumns is null || destKey is null || !keyColumns.Select(column => column.Name).SequenceEqual(destKey.Select(column => column.Name)))
                {
                    result.Notes.Add("Primary key columns differ between source and destination. Exact comparison is blocked.");
                    result.Completeness = Completeness.Blocked;
                    return null;
                }
                if (!keyColumns.All(column => column.NotNull && destKey.Single(item => item.Name == column.Name).NotNull))
                {
                    result.Notes.Add("Primary key columns must be NOT NULL on both sides.");
                    result.Completeness = Completeness.Blocked;
                    return null;
                }
                if (keyColumns.Any(column => !comparable.Any(item => item.Name == column.Name)))
                {
                    result.Notes.Add("A primary-key column is missing or has an incompatible type. Exact comparison is blocked.");
                    result.Completeness = Completeness.Blocked;
                    return null;
                }
                description = "Primary key (" + string.Join(", ", keyColumns.Select(column => column.Name)) + ")";
                repair = true;
            }
        }

        if (keyColumns is null)
        {
            if (comparable.Any(column => !Canonical.TrySort(column, out var kind, out _, out _) || kind == SortKind.Unsupported) &&
                comparable.Any(column => column.TypeName is "json" or "jsonb" or "bytea"))
            {
                // Diagnostic ordering uses canonical text, including json and bytea text, so this is feasible.
            }
            description = "No reliable key. Diagnostic multiset comparison of canonical row images; automatic repair is disabled.";
            result.Notes.Add(description);
            repair = false;
            return BuildPlan(source, destination, mappedSchema, comparable, comparable, description, repair, diagnostic: true);
        }

        foreach (var column in keyColumns)
        {
            if (!Canonical.TrySort(column, out var kind, out _, out _) || kind == SortKind.Unsupported)
            {
                result.Notes.Add($"Key column {column.Name} cannot be ordered portably. Exact comparison is blocked.");
                result.Completeness = Completeness.Blocked;
                return null;
            }
        }
        return BuildPlan(source, destination, mappedSchema, keyColumns, comparable, description, repair, diagnostic: false);
    }

    private static KeyPlan BuildPlan(TableInfo source, TableInfo destination, string mappedSchema, List<ColumnInfo> keyColumns, List<ColumnInfo> valueColumns, string description, bool repair, bool diagnostic)
    {
        var sorts = new List<string>();
        var orders = new List<string>();
        var kinds = new List<SortKind>();
        if (diagnostic)
        {
            for (var i = 0; i < valueColumns.Count; i++)
            {
                Canonical.TryExpression(valueColumns[i], out var expression, out _);
                var alias = "pgcmp_k" + i;
                sorts.Add(expression + " AS " + alias);
                orders.Add("(" + expression + ") COLLATE \"C\"");
                kinds.Add(SortKind.Text);
            }
        }
        else
        {
            for (var i = 0; i < keyColumns.Count; i++)
            {
                Canonical.TrySort(keyColumns[i], out var kind, out var select, out var order);
                var alias = "pgcmp_k" + i;
                sorts.Add(select + " AS " + alias);
                orders.Add(kind == SortKind.Text ? order : alias);
                kinds.Add(kind);
            }
        }
        var values = new List<string>();
        for (var i = 0; i < valueColumns.Count; i++)
        {
            Canonical.TryExpression(valueColumns[i], out var expression, out _);
            values.Add(expression + " AS pgcmp_v" + i);
        }
        string Select(string schema, string table) =>
            "SELECT " + string.Join(", ", sorts.Concat(values)) +
            " FROM " + Ident.Qualify(schema, table) +
            " ORDER BY " + string.Join(", ", orders);

        return new KeyPlan
        {
            KeyColumns = diagnostic ? valueColumns : keyColumns,
            ValueColumns = valueColumns,
            KeyKinds = kinds.ToArray(),
            Description = description,
            RepairAllowed = repair,
            Diagnostic = diagnostic,
            SourceSelect = Select(source.Schema, source.Name),
            DestinationSelect = Select(mappedSchema, destination.Name),
        };
    }

    private static bool KeyIsValid(TableInfo source, TableInfo destination, DatabaseInventory sourceInventory, DatabaseInventory destinationInventory, string mappedSchema, List<ColumnInfo> keyColumns, out string reason)
    {
        reason = "";
        if (keyColumns.Any(column => !column.NotNull || destination.Columns.First(item => item.Name == column.Name).NotNull == false))
        {
            reason = "one or more key columns are nullable.";
            return false;
        }
        if (!HasUnique(sourceInventory, source.Schema, source.Name, keyColumns) || !HasUnique(destinationInventory, mappedSchema, destination.Name, keyColumns))
        {
            reason = "no validated unique constraint or unique index covers exactly these columns on both sides.";
            return false;
        }
        return true;
    }

    private static bool HasUnique(DatabaseInventory inventory, string schema, string table, List<ColumnInfo> keyColumns)
    {
        var names = keyColumns.Select(column => column.Name).ToArray();
        var constraint = inventory.Constraints.Any(item =>
            item.Schema == schema && item.Table == table && item.Validated && item.Type is 'p' or 'u' &&
            item.Columns.Count == names.Length && item.Columns.All(names.Contains));
        if (constraint) return true;
        return inventory.Indexes.Any(item =>
            item.Schema == schema && item.Table == table && item.Unique && !item.HasExpressions && !item.Partial &&
            item.Columns.Count == names.Length && item.Columns.All(names.Contains));
    }

    private static List<ColumnInfo>? ResolveColumns(TableInfo table, IReadOnlyList<string> names)
    {
        var columns = new List<ColumnInfo>();
        foreach (var name in names)
        {
            var column = table.Columns.FirstOrDefault(item => item.Name == name);
            if (column is null) return null;
            columns.Add(column);
        }
        return columns;
    }

    private static async Task StreamMergeAsync(
        NpgsqlConnection source,
        NpgsqlConnection destination,
        TableInfo table,
        string mappedSchema,
        KeyPlan plan,
        TableDataResult result,
        DataCompareOptions options,
        string spillDirectory,
        CancellationToken cancellationToken)
    {
        var batch = Math.Clamp(options.BatchSize, 1, 20000);
        var previewLimit = Math.Clamp(options.PreviewLimit, 1, 500);
        var spillName = Path.Combine(spillDirectory, Sanitize(table.Schema) + "." + Sanitize(table.Name) + ".ndjson");
        await using var spill = new StreamWriter(spillName, false, new UTF8Encoding(false));
        await using var _ = Defer(async () =>
        {
            await CloseCursorAsync(source, "pgcmp_src");
            await CloseCursorAsync(destination, "pgcmp_dst");
        });
        await DeclareAsync(source, "pgcmp_src", plan.SourceSelect, cancellationToken);
        await DeclareAsync(destination, "pgcmp_dst", plan.DestinationSelect, cancellationToken);

        var left = new Queue<CompareRow>();
        var right = new Queue<CompareRow>();
        long matched = 0, missing = 0, extra = 0, changed = 0, sourceCount = 0, destCount = 0;
        var preview = new List<RowPreview>();

        async Task<bool> Pull(NpgsqlConnection connection, string cursor, Queue<CompareRow> queue, bool countingSource)
        {
            if (queue.Count > 0) return true;
            var rows = await FetchAsync(connection, cursor, batch, plan, cancellationToken);
            if (countingSource) sourceCount += rows.Count;
            else destCount += rows.Count;
            foreach (var row in rows) queue.Enqueue(row);
            return queue.Count > 0;
        }

        var hasLeft = await Pull(source, "pgcmp_src", left, true);
        var hasRight = await Pull(destination, "pgcmp_dst", right, false);
        while (hasLeft || hasRight)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!hasRight)
            {
                missing++;
                Record("missing", left.Dequeue(), null);
                hasLeft = left.Count > 0 || await Pull(source, "pgcmp_src", left, true);
                continue;
            }
            if (!hasLeft)
            {
                extra++;
                Record("destination-only", right.Dequeue(), null);
                hasRight = right.Count > 0 || await Pull(destination, "pgcmp_dst", right, false);
                continue;
            }
            var cmp = RowMerger.CompareKeys(left.Peek().Key, right.Peek().Key, plan.KeyKinds);
            if (cmp == 0)
            {
                var l = left.Dequeue();
                var r = right.Dequeue();
                if (RowMerger.ValuesEqual(l.Values, r.Values)) matched++;
                else
                {
                    changed++;
                    Record("changed", l, r);
                }
                hasLeft = left.Count > 0 || await Pull(source, "pgcmp_src", left, true);
                hasRight = right.Count > 0 || await Pull(destination, "pgcmp_dst", right, false);
            }
            else if (cmp < 0)
            {
                missing++;
                Record("missing", left.Dequeue(), null);
                hasLeft = left.Count > 0 || await Pull(source, "pgcmp_src", left, true);
            }
            else
            {
                extra++;
                Record("destination-only", right.Dequeue(), null);
                hasRight = right.Count > 0 || await Pull(destination, "pgcmp_dst", right, false);
            }
        }

        result.Matching = matched;
        result.MissingOnDestination = missing;
        result.DestinationOnly = extra;
        result.Changed = changed;
        result.SourceCount = sourceCount;
        result.DestinationCount = destCount;
        result.Preview = preview;
        result.SpillFile = spillName;
        if (result.Completeness != Completeness.Partial && result.Completeness != Completeness.Failed)
            result.Completeness = Completeness.Complete;
        if (!plan.RepairAllowed) result.RepairAllowed = false;

        void Record(string kind, CompareRow row, CompareRow? other)
        {
            var columns = new List<ColumnDiff>();
            for (var i = 0; i < plan.ValueColumns.Count; i++)
            {
                var sourceValue = kind == "destination-only" ? null : row.Values[i];
                var destValue = kind switch
                {
                    "missing" => null,
                    "destination-only" => row.Values[i],
                    _ => other!.Values[i],
                };
                if (kind == "changed" && string.Equals(sourceValue, destValue, StringComparison.Ordinal)) continue;
                var valueColumn = plan.ValueColumns[i];
                columns.Add(new ColumnDiff { Column = valueColumn.Name, Source = sourceValue, Destination = destValue, TypeName = valueColumn.TypeName, Generated = valueColumn.Generated, Identity = valueColumn.Identity });
            }
            var previewRow = new RowPreview { Kind = kind, Key = row.KeyDisplay, Columns = columns };
            if (preview.Count < previewLimit) preview.Add(previewRow);
            if (plan.RepairAllowed && kind != "destination-only")
            {
                var payload = new SpillRow
                {
                    Kind = kind,
                    KeyDisplay = row.KeyDisplay,
                    Keys = plan.KeyColumns.Select((column, index) => new SpillKey
                    {
                        Name = column.Name,
                        TypeName = column.TypeName,
                        FormattedType = column.FormattedType,
                        Canonical = row.Values[plan.ValueColumns.FindIndex(item => item.Name == column.Name)],
                    }).ToList(),
                    Columns = columns,
                };
                spill.WriteLine(JsonSerializer.Serialize(payload));
            }
        }
    }

    private static async Task DeclareAsync(NpgsqlConnection connection, string cursor, string select, CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("DECLARE " + cursor + " NO SCROLL CURSOR FOR " + select, connection) { CommandTimeout = 0 };
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Could not open the read cursor. " + PgErrors.Describe(ex) + " SQL: " + select, ex);
        }
    }

    private static async Task<List<CompareRow>> FetchAsync(NpgsqlConnection connection, string cursor, int batch, KeyPlan plan, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"FETCH {batch} FROM {cursor}", connection) { CommandTimeout = 0 };
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var rows = new List<CompareRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = new object?[plan.KeyKinds.Length];
            for (var i = 0; i < key.Length; i++)
                key[i] = reader.IsDBNull(i) ? null : Box(reader, i, plan.KeyKinds[i]);
            var values = new string?[plan.ValueColumns.Count];
            for (var i = 0; i < values.Length; i++)
                values[i] = reader.IsDBNull(key.Length + i) ? null : reader.GetString(key.Length + i);
            var displayParts = plan.Diagnostic
                ? values.Select((value, index) => plan.ValueColumns[index].Name + "=" + (value ?? "NULL"))
                : plan.KeyColumns.Select(column =>
                {
                    var index = plan.ValueColumns.FindIndex(item => item.Name == column.Name);
                    return column.Name + "=" + (index >= 0 ? values[index] ?? "NULL" : "?");
                });
            rows.Add(new CompareRow
            {
                Key = key,
                Values = values,
                ColumnNames = plan.ValueColumns.Select(column => column.Name).ToArray(),
                KeyDisplay = string.Join(", ", displayParts),
            });
        }
        return rows;
    }

    private static object? Box(NpgsqlDataReader reader, int ordinal, SortKind kind) => kind switch
    {
        SortKind.Text => reader.GetString(ordinal),
        SortKind.Bytes => reader.GetFieldValue<byte[]>(ordinal),
        SortKind.Bool => reader.GetBoolean(ordinal),
        SortKind.Int64 => reader.GetInt64(ordinal),
        SortKind.Decimal => reader.GetDecimal(ordinal),
        SortKind.Float => reader.GetDouble(ordinal),
        SortKind.Date => reader.GetFieldValue<DateOnly>(ordinal),
        SortKind.Timestamp => reader.GetDateTime(ordinal),
        SortKind.Timestamptz => reader.GetFieldValue<DateTimeOffset>(ordinal),
        _ => reader.GetValue(ordinal),
    };

    private static async Task FingerprintAsync(PgSession source, PgSession destination, TableInfo table, TableInfo destinationTable, string mappedSchema, TableDataResult result, DataCompareOptions options, CancellationToken cancellationToken)
    {
        var scratch = new TableDataResult();
        var key = ChooseKey(table, destinationTable, new DatabaseInventory { Tables = [table] }, new DatabaseInventory { Tables = [destinationTable] }, mappedSchema, new TableSelection(), scratch);
        if (key is null)
        {
            result.Notes.Add("Chunk fingerprints were skipped because the rows cannot be ordered.");
            return;
        }
        var chunk = Math.Clamp(options.FingerprintChunkSize, 100, 100000);
        var left = await ChunkHashesAsync(source.Connection, key.SourceSelect, key, chunk, cancellationToken);
        var right = await ChunkHashesAsync(destination.Connection, key.DestinationSelect, key, chunk, cancellationToken);
        var mismatches = 0;
        var count = Math.Max(left.Count, right.Count);
        for (var i = 0; i < count; i++)
        {
            var l = i < left.Count ? left[i] : "";
            var r = i < right.Count ? right[i] : "";
            if (!string.Equals(l, r, StringComparison.Ordinal)) mismatches++;
        }
        result.FingerprintMismatchedChunks = mismatches;
        result.Notes.Add(mismatches == 0
            ? "Chunk fingerprints matched. This still does not prove exact equality."
            : $"{mismatches} fingerprint chunk(s) differ. This is not a row-level diff.");
    }

    private static async Task<List<string>> ChunkHashesAsync(NpgsqlConnection connection, string select, KeyPlan plan, int chunk, CancellationToken cancellationToken)
    {
        var hashes = new List<string>();
        await using var _ = Defer(async () => await CloseCursorAsync(connection, "pgcmp_fp"));
        await DeclareAsync(connection, "pgcmp_fp", select, cancellationToken);
        using var md = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var inChunk = 0;
        while (true)
        {
            var rows = await FetchAsync(connection, "pgcmp_fp", Math.Min(chunk, 2000), plan, cancellationToken);
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                var line = string.Join('\u001f', row.Values.Select(value => value ?? "\u0000"));
                md.AppendData(Encoding.UTF8.GetBytes(line));
                md.AppendData(new byte[] { 0x0a });
                inChunk++;
                if (inChunk == chunk)
                {
                    hashes.Add(Convert.ToHexString(md.GetHashAndReset()));
                    inChunk = 0;
                }
            }
            if (rows.Count < Math.Min(chunk, 2000)) break;
        }
        if (inChunk > 0) hashes.Add(Convert.ToHexString(md.GetHashAndReset()));
        return hashes;
    }

    private static async Task RecoverReadTransactionAsync(NpgsqlConnection connection)
    {
        try
        {
            await using var rollback = new NpgsqlCommand("ROLLBACK", connection);
            await rollback.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // Already outside a transaction.
        }
        try
        {
            await using var begin = new NpgsqlCommand("BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY", connection);
            await begin.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // The caller still reports the original table error.
        }
    }

    private static async Task CloseCursorAsync(NpgsqlConnection connection, string cursor)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("CLOSE " + cursor, connection);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // The cursor may never have been opened.
        }
    }

    private static async Task<long?> TryCountAsync(NpgsqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        try
        {
            // A savepoint keeps one failed count from aborting the read transaction for every later table.
            await using (var save = new NpgsqlCommand("SAVEPOINT pgcmp_count", connection))
                await save.ExecuteNonQueryAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM " + Ident.Qualify(schema, table), connection) { CommandTimeout = 0 };
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));
            await using var release = new NpgsqlCommand("RELEASE SAVEPOINT pgcmp_count", connection);
            await release.ExecuteNonQueryAsync(cancellationToken);
            return count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await using var back = new NpgsqlCommand("ROLLBACK TO SAVEPOINT pgcmp_count", connection);
                await back.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch
            {
                // Not inside a transaction or the connection is gone; the count simply stays unknown.
            }
            return null;
        }
    }

    private static bool RlsLimits(TableInfo table, ServerIdentity identity)
    {
        if (!table.RowSecurity) return false;
        if (identity.IsSuperuser || identity.BypassRls) return false;
        if (table.Owner == identity.UserName && !table.ForceRowSecurity) return false;
        return true;
    }

    private static string Inverse(CompareScope scope, string destinationSchema)
    {
        foreach (var pair in scope.SchemaMap)
            if (pair.Value == destinationSchema) return pair.Key;
        return destinationSchema;
    }

    private static string Sanitize(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray();
        return new string(chars);
    }

    private static IAsyncDisposable Defer(Func<Task> action) => new DeferDispose(action);

    private sealed class DeferDispose(Func<Task> action) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await action();
    }

    public sealed class SpillRow
    {
        public string Kind { get; set; } = "";
        public string KeyDisplay { get; set; } = "";
        public List<SpillKey> Keys { get; set; } = [];
        public List<ColumnDiff> Columns { get; set; } = [];
    }

    public sealed class SpillKey
    {
        public string Name { get; set; } = "";
        public string TypeName { get; set; } = "";
        public string FormattedType { get; set; } = "";
        public string? Canonical { get; set; }
    }
}
