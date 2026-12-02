using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace PgCompare.Engine;

public static class RepairApplier
{
    // Type names that BindKey writes into SQL text. Accepts what format_type returns: an optional schema qualifier, a plain
    // or double-quoted type name, an optional precision, an optional "with/without time zone" and array brackets.
    private static readonly Regex SafeType = new(
        @"^(?:(?:[A-Za-z_][A-Za-z0-9_]*|""(?:[^""]|"""")+"")\.)?(?:[A-Za-z_][A-Za-z0-9_ ]*|""(?:[^""]|"""")+"")(?:\(\d+(?:,\s*\d+)?\))?(?: with(?:out)? time zone)?(?:\[\])*$",
        RegexOptions.Compiled);

    public static async Task<RepairExecutionReport> ApplyAsync(
        ConnectionProfile sourceProfile,
        ConnectionProfile destinationProfile,
        RepairPlan plan,
        CompareScope scope,
        DatabaseInventory sourceInventory,
        ApplyRequest request,
        IProgress<EngineProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!request.Approve)
            throw new InvalidOperationException("Repair was not approved. No destination changes were made.");
        if (!string.Equals(request.ConfirmationDatabase.Trim(), plan.Destination.Database, StringComparison.Ordinal))
            throw new InvalidOperationException("Type the destination database name exactly to confirm the target. No changes were made.");

        var started = DateTimeOffset.UtcNow;
        var outcomes = new List<ActionOutcome>();
        await using var source = await PgSession.OpenAsync(sourceProfile, readOnly: true, cancellationToken);
        await using var destination = await PgSession.OpenAsync(destinationProfile, readOnly: false, cancellationToken);
        if (source.Identity.SystemIdentifier != plan.Source.SystemIdentifier || source.Identity.DatabaseOid != plan.Source.DatabaseOid)
            throw new InvalidOperationException("Source identity changed since the plan was built. Run a fresh comparison. No changes were made.");
        if (destination.Identity.SystemIdentifier != plan.Destination.SystemIdentifier || destination.Identity.DatabaseOid != plan.Destination.DatabaseOid)
            throw new InvalidOperationException("Destination identity changed since the plan was built. Run a fresh comparison. No changes were made.");
        SameDatabase.EnsureRepairAllowed(source.Identity, destination.Identity);

        var freshSource = await CatalogReader.ReadAsync(source, scope.Schemas, cancellationToken);
        var freshDestination = await CatalogReader.ReadAsync(destination, scope.Schemas.Select(scope.Map).Distinct().ToList(), cancellationToken);
        var fresh = SchemaComparer.Compare(freshSource, freshDestination, scope);
        if (!string.Equals(fresh.Fingerprint, plan.Fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Schema fingerprint changed since the plan was built. The plan is stale. Run a fresh comparison. No changes were made.");
        await ResetSessionAsync(destination.Connection, cancellationToken);

        var selected = request.ActionIds.ToHashSet(StringComparer.Ordinal);
        var chosen = plan.Actions.Where(item => selected.Contains(item.Id)).ToList();
        if (chosen.Count == 0) throw new InvalidOperationException("No repair actions were selected.");
        foreach (var action in chosen)
        {
            if (!action.ApplySupported)
                throw new InvalidOperationException(action.Title + " cannot be applied: " + action.BlockReason);
            if (action.Kind == RepairKind.UpdateChangedRows && !request.IncludeChangedRowUpdates)
                throw new InvalidOperationException("Changed-row updates require the explicit opt-in flag as well as a selected action.");
            if (action.Kind == RepairKind.AdvanceSequence && !request.IncludeSequenceAdvances)
                throw new InvalidOperationException("Sequence advances require the explicit opt-in flag. They are not rollback-safe.");
            var missing = action.DependsOn.Where(id => plan.Actions.Any(item => item.Id == id && item.ApplySupported) && !selected.Contains(id)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException(action.Title + " depends on actions that were not selected: " + string.Join(", ", missing));
        }

        var order = Order(chosen);
        progress?.Report(new EngineProgress { Phase = "Repair", Detail = "Applying " + order.Count + " action(s)", Total = order.Count });
        var index = 0;
        var cancelled = false;
        foreach (var action in order)
        {
            // Cancelling must not throw away the report: earlier actions are already committed.
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            index++;
            // Do not run an action whose prerequisite failed: its rows or constraints would only fail or leave orphans.
            var failedParent = action.DependsOn.FirstOrDefault(id => outcomes.Any(item => item.ActionId == id && item.Status is "failed" or "cancelled"));
            if (failedParent is not null)
            {
                outcomes.Add(new ActionOutcome
                {
                    ActionId = action.Id,
                    Title = action.Title,
                    Status = "skipped",
                    Notes = { "Skipped because " + failedParent + " did not apply." },
                });
                continue;
            }
            progress?.Report(new EngineProgress { Phase = "Repair", Detail = action.Title, Completed = index - 1, Total = order.Count });
            try
            {
                outcomes.Add(await ExecuteAsync(source, destination, action, sourceInventory, scope, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                // Uncommitted work of the running action is rolled back when the destination session is disposed.
                outcomes.Add(new ActionOutcome
                {
                    ActionId = action.Id,
                    Title = action.Title,
                    Status = "cancelled",
                    Notes = { "Cancelled while this action was running. Any uncommitted work was rolled back." },
                });
                cancelled = true;
                break;
            }
        }

        var failed = outcomes.Count(item => item.Status == "failed");
        var rowProblems = outcomes.Any(item => item.Status is "partial" or "skipped" || item.Failed > 0 || item.Conflicted > 0 || item.Stale > 0);
        var problems = failed > 0 || rowProblems;
        var partial = (problems || cancelled) && outcomes.Any(item => item.Status is "applied" or "partial");
        var summary = cancelled
            ? "Repair was cancelled. Actions listed as applied were committed before the cancel; the running action was rolled back. Review the outcome list and run a fresh comparison."
            : problems
                ? "Repair finished with failures or rows that were not applied. Earlier transactions may have committed. Review the outcome list and run a fresh comparison."
                : "Selected fixes finished. This is not verification — run a fresh comparison.";
        return new RepairExecutionReport
        {
            StartedAt = started,
            EndedAt = DateTimeOffset.UtcNow,
            Partial = partial || cancelled || failed > 0 && outcomes.Any(item => item.Status != "failed"),
            Summary = summary,
            Outcomes = outcomes,
            Notes =
            [
                "Source was opened read-only. Destination writes used a separate connection.",
                "Verification is a new pair of snapshots and is not a cross-server atomic guarantee.",
                plan.SequenceChangesAreRollbackSafe ? "" : "Any sequence advance in this run is not rolled back with the table transactions.",
            ],
        };
    }

    internal static List<RepairAction> Order(List<RepairAction> actions)
    {
        var rank = new Dictionary<RepairKind, int>
        {
            [RepairKind.CreateSchema] = 0,
            [RepairKind.CreateTable] = 1,
            [RepairKind.AddColumn] = 2,
            [RepairKind.InsertMissingRows] = 3,
            [RepairKind.CreateIndex] = 4,
            [RepairKind.AddConstraint] = 5,
            [RepairKind.UpdateChangedRows] = 6,
            [RepairKind.AdvanceSequence] = 7,
        };
        var nodes = actions.Select(item => item.Id).ToList();
        var edges = actions.SelectMany(item => item.DependsOn.Where(nodes.Contains).Select(dep => (item.Id, dep)));
        var sorted = DependencyOrder.Sort(nodes, edges, out var cyclic);
        if (cyclic.Count > 0)
            throw new InvalidOperationException("Repair dependency cycle: " + string.Join(", ", cyclic));
        var byId = actions.ToDictionary(item => item.Id);
        return sorted.Select(id => byId[id]).OrderBy(item => rank[item.Kind]).ThenBy(item => sorted.IndexOf(item.Id)).ToList();
    }

    private static async Task<ActionOutcome> ExecuteAsync(PgSession source, PgSession destination, RepairAction action, DatabaseInventory sourceInventory, CompareScope scope, CancellationToken cancellationToken)
    {
        var outcome = new ActionOutcome { ActionId = action.Id, Title = action.Title };
        try
        {
            switch (action.Kind)
            {
                case RepairKind.CreateSchema:
                case RepairKind.CreateTable:
                case RepairKind.AddColumn:
                case RepairKind.CreateIndex:
                case RepairKind.AddConstraint:
                    await RunSqlAsync(destination.Connection, action.SqlPreview, cancellationToken);
                    outcome.Status = "applied";
                    break;
                case RepairKind.InsertMissingRows:
                    await InsertAsync(source, destination, action, sourceInventory, scope, outcome, cancellationToken);
                    break;
                case RepairKind.UpdateChangedRows:
                    await UpdateAsync(source, destination, action, sourceInventory, scope, outcome, cancellationToken);
                    break;
                case RepairKind.AdvanceSequence:
                    await AdvanceSequenceAsync(destination.Connection, action, outcome, cancellationToken);
                    break;
                default:
                    outcome.Status = "failed";
                    outcome.Error = "Unsupported repair kind.";
                    break;
            }
            if (outcome.Status is "applied" or "partial")
                await RestartAsync(destination.Connection, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome.Status = "failed";
            outcome.Error = PgErrors.Describe(ex);
            await RollbackQuietly(destination.Connection);
        }
        return outcome;
    }

    private static async Task RestartAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var commit = new NpgsqlCommand("COMMIT", connection))
            await commit.ExecuteNonQueryAsync(cancellationToken);
        await using var begin = new NpgsqlCommand("BEGIN ISOLATION LEVEL READ COMMITTED READ WRITE", connection);
        await begin.ExecuteNonQueryAsync(cancellationToken);
    }

    // The catalog reads ran with search_path set to pg_catalog so that definitions come back fully qualified. The writes
    // must run with the database's own search_path, because triggers and defaults may name tables without a schema.
    // RESET runs outside a transaction block so a later ROLLBACK cannot undo it.
    private static async Task ResetSessionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        foreach (var sql in new[] { "COMMIT", "RESET search_path", "BEGIN ISOLATION LEVEL READ COMMITTED READ WRITE" })
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task RunSqlAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertAsync(PgSession source, PgSession destination, RepairAction action, DatabaseInventory sourceInventory, CompareScope scope, ActionOutcome outcome, CancellationToken cancellationToken)
    {
        var sourceTable = sourceInventory.Tables.First(item => scope.Map(item.Schema) == action.TableSchema && item.Name == action.TableName);
        var columns = sourceTable.Columns.Where(item => string.IsNullOrEmpty(item.Generated)).OrderBy(item => item.Position).ToList();
        // Stream the spill file: it can hold millions of rows.
        var rows = File.ReadLines(action.SpillFile!)
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<DataComparer.SpillRow>(line)!)
            .Where(row => row.Kind == "missing");
        var keyColumns = rows.FirstOrDefault()?.Keys ?? [];
        // Only key types are written into SQL text (BindKey), so only they need the type-name check.
        foreach (var key in keyColumns)
        {
            if (!SafeType.IsMatch(key.FormattedType))
                throw new InvalidOperationException("Refusing to interpolate an unexpected type name: " + key.FormattedType);
        }
        var always = columns.Any(item => item.Identity == "a");
        var insertColumns = string.Join(", ", columns.Select(item => Ident.Quote(item.Name)));
        var insertValues = string.Join(", ", columns.Select((item, index) => Bind(item, "@v" + index)));
        var overriding = always ? " OVERRIDING SYSTEM VALUE" : "";
        var insertSql = "INSERT INTO " + Ident.Qualify(action.TableSchema!, action.TableName!) + " (" + insertColumns + ")" + overriding + " VALUES (" + insertValues + ")";
        var existsSql = "SELECT 1 FROM " + Ident.Qualify(action.TableSchema!, action.TableName!) + " WHERE " + string.Join(" AND ", keyColumns.Select((item, index) => Ident.Quote(item.Name) + " = " + BindKey(item, "@k" + index)));
        var sourceSql = "SELECT " + string.Join(", ", columns.Select(SelectExpression)) + " FROM " + Ident.Qualify(sourceTable.Schema, sourceTable.Name) + " WHERE " + string.Join(" AND ", keyColumns.Select((item, index) => Ident.Quote(item.Name) + " = " + BindKey(item, "@k" + index)));

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var save = new NpgsqlCommand("SAVEPOINT pgcmp_row", destination.Connection);
            await save.ExecuteNonQueryAsync(cancellationToken);
            try
            {
                if (await ExistsAsync(destination.Connection, existsSql, row.Keys, cancellationToken))
                {
                    outcome.Skipped++;
                    await ReleaseAsync(destination.Connection, cancellationToken);
                    continue;
                }
                await using var read = new NpgsqlCommand(sourceSql, source.Connection) { CommandTimeout = 0 };
                BindKeys(read, row.Keys);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    outcome.Skipped++;
                    outcome.Notes.Add(row.KeyDisplay + " disappeared from the source and was skipped.");
                    await reader.DisposeAsync();
                    await ReleaseAsync(destination.Connection, cancellationToken);
                    continue;
                }
                var values = new object?[columns.Count];
                for (var i = 0; i < columns.Count; i++) values[i] = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                await reader.DisposeAsync();
                await using var insert = new NpgsqlCommand(insertSql, destination.Connection) { CommandTimeout = 0 };
                for (var i = 0; i < columns.Count; i++) AddValue(insert, "v" + i, columns[i], values[i] ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                outcome.Inserted++;
                await ReleaseAsync(destination.Connection, cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                outcome.Conflicted++;
                outcome.Notes.Add(row.KeyDisplay + " conflicted: " + ex.MessageText);
                await RollbackToAsync(destination.Connection);
            }
            catch (PostgresException ex)
            {
                outcome.Failed++;
                outcome.Notes.Add(row.KeyDisplay + " failed: " + ex.MessageText);
                await RollbackToAsync(destination.Connection);
                if (outcome.Failed >= 25)
                {
                    outcome.Notes.Add("Stopped after 25 failed rows.");
                    break;
                }
            }
        }
        outcome.Status = outcome.Failed > 0 || outcome.Conflicted > 0 ? "partial" : "applied";
    }

    private static async Task UpdateAsync(PgSession source, PgSession destination, RepairAction action, DatabaseInventory sourceInventory, CompareScope scope, ActionOutcome outcome, CancellationToken cancellationToken)
    {
        var sourceTable = sourceInventory.Tables.First(item => scope.Map(item.Schema) == action.TableSchema && item.Name == action.TableName);
        var rows = File.ReadLines(action.SpillFile!)
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<DataComparer.SpillRow>(line)!)
            .Where(row => row.Kind == "changed");
        var keyColumns = rows.First().Keys;
        var writable = sourceTable.Columns.Where(item => string.IsNullOrEmpty(item.Generated) && keyColumns.All(key => key.Name != item.Name)).OrderBy(item => item.Position).ToList();
        foreach (var key in keyColumns)
        {
            if (!SafeType.IsMatch(key.FormattedType))
                throw new InvalidOperationException("Refusing to interpolate an unexpected type name: " + key.FormattedType);
        }
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var save = new NpgsqlCommand("SAVEPOINT pgcmp_row", destination.Connection);
            await save.ExecuteNonQueryAsync(cancellationToken);
            try
            {
                // Write only the columns that were compared and are guarded by the optimistic check below.
                var written = writable.Where(item => row.Columns.Any(diff => diff.Column == item.Name)).ToList();
                if (written.Count == 0)
                {
                    await ReleaseAsync(destination.Connection, cancellationToken);
                    continue;
                }
                var sourceSql = "SELECT " + string.Join(", ", written.Select(SelectExpression)) +
                                " FROM " + Ident.Qualify(sourceTable.Schema, sourceTable.Name) +
                                " WHERE " + string.Join(" AND ", row.Keys.Select((item, index) => Ident.Quote(item.Name) + " = " + BindKey(item, "@k" + index)));
                await using var read = new NpgsqlCommand(sourceSql, source.Connection) { CommandTimeout = 0 };
                BindKeys(read, row.Keys);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    outcome.Stale++;
                    outcome.Notes.Add(row.KeyDisplay + " is no longer on the source.");
                    await reader.DisposeAsync();
                    await ReleaseAsync(destination.Connection, cancellationToken);
                    continue;
                }
                var values = new object?[written.Count];
                for (var i = 0; i < written.Count; i++) values[i] = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                await reader.DisposeAsync();

                var sets = written.Select((item, index) => Ident.Quote(item.Name) + " = @v" + index);
                var checks = row.Columns.Select((item, index) =>
                {
                    var column = sourceTable.Columns.First(candidate => candidate.Name == item.Column);
                    Canonical.TryExpression(column, out var expression, out _);
                    return "(" + expression + ") IS NOT DISTINCT FROM @o" + index;
                });
                var where = string.Join(" AND ", row.Keys.Select((item, index) => Ident.Quote(item.Name) + " = " + BindKey(item, "@k" + index)).Concat(checks));
                var updateSql = "UPDATE " + Ident.Qualify(action.TableSchema!, action.TableName!) + " SET " + string.Join(", ", sets) + " WHERE " + where;
                await using var update = new NpgsqlCommand(updateSql, destination.Connection) { CommandTimeout = 0 };
                BindKeys(update, row.Keys);
                for (var i = 0; i < written.Count; i++) AddValue(update, "v" + i, written[i], values[i] ?? DBNull.Value);
                for (var i = 0; i < row.Columns.Count; i++)
                    update.Parameters.AddWithValue("o" + i, (object?)row.Columns[i].Destination ?? DBNull.Value);
                var affected = await update.ExecuteNonQueryAsync(cancellationToken);
                if (affected == 1) outcome.Updated++;
                else outcome.Stale++;
                await ReleaseAsync(destination.Connection, cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                outcome.Conflicted++;
                outcome.Notes.Add(row.KeyDisplay + " update conflicted: " + ex.MessageText);
                await RollbackToAsync(destination.Connection);
            }
            catch (PostgresException ex)
            {
                outcome.Failed++;
                outcome.Notes.Add(row.KeyDisplay + " update failed: " + ex.MessageText);
                await RollbackToAsync(destination.Connection);
            }
        }
        outcome.Status = outcome.Failed > 0 || outcome.Stale > 0 || outcome.Conflicted > 0 ? "partial" : "applied";
    }

    private static async Task AdvanceSequenceAsync(NpgsqlConnection connection, RepairAction action, ActionOutcome outcome, CancellationToken cancellationToken)
    {
        await using (var commit = new NpgsqlCommand("COMMIT", connection))
            await commit.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            await using var cmd = new NpgsqlCommand(action.SqlPreview, connection) { CommandTimeout = 0 };
            await cmd.ExecuteScalarAsync(cancellationToken);
            outcome.Status = "applied";
            outcome.Notes.Add("setval has executed outside the data transaction and will not roll back.");
        }
        finally
        {
            await using var begin = new NpgsqlCommand("BEGIN ISOLATION LEVEL READ COMMITTED READ WRITE", connection);
            await begin.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static string Bind(ColumnInfo column, string parameter) => parameter;

    private static void AddValue(NpgsqlCommand command, string name, ColumnInfo column, object value)
    {
        if (value is JsonDocument document)
            value = document.RootElement.GetRawText();
        var parameter = command.Parameters.AddWithValue(name, value);
        if (column.TypeName == "json") parameter.NpgsqlDbType = NpgsqlDbType.Json;
        if (column.TypeName == "jsonb") parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
        // Sent untyped, so PostgreSQL infers the column's type from the text.
        if (NeedsText(column)) parameter.NpgsqlDbType = NpgsqlDbType.Unknown;
    }

    // These types are read as text and sent back untyped: Npgsql's .NET types cannot hold every value (numeric has more
    // digits than decimal, and a timetz offset cannot be written back through DateTimeOffset) and enum values arrive as text.
    private static bool NeedsText(ColumnInfo column) =>
        column.TypeType == 'e' || column.TypeCategory == "A" || column.TypeName is "numeric" or "timetz";

    private static string SelectExpression(ColumnInfo column) =>
        NeedsText(column) ? Ident.Quote(column.Name) + "::text" : Ident.Quote(column.Name);

    private static string BindKey(DataComparer.SpillKey key, string parameter) => key.TypeName switch
    {
        "bytea" => "decode(" + parameter + ", 'hex')",
        "float4" or "float8" => parameter + "::" + key.TypeName,
        _ => "CAST(" + parameter + " AS " + key.FormattedType + ")",
    };

    private static void BindKeys(NpgsqlCommand command, List<DataComparer.SpillKey> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            var canonical = keys[i].Canonical;
            // Float keys are stored as the hex of their binary value, which PostgreSQL cannot cast back to a float.
            if (canonical is not null && keys[i].TypeName is "float4" or "float8") canonical = Canonical.FloatText(keys[i].TypeName, canonical);
            command.Parameters.AddWithValue("k" + i, (object?)canonical ?? DBNull.Value);
        }
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, string sql, List<DataComparer.SpillKey> keys, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        BindKeys(cmd, keys);
        var value = await cmd.ExecuteScalarAsync(cancellationToken);
        return value is not null;
    }

    private static async Task ReleaseAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("RELEASE SAVEPOINT pgcmp_row", connection);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RollbackToAsync(NpgsqlConnection connection)
    {
        // ROLLBACK TO keeps the savepoint defined, so release it too or one subtransaction piles up per failed row.
        await using var cmd = new NpgsqlCommand("ROLLBACK TO SAVEPOINT pgcmp_row; RELEASE SAVEPOINT pgcmp_row", connection);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static async Task RollbackQuietly(NpgsqlConnection connection)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("ROLLBACK", connection);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
            await using var begin = new NpgsqlCommand("BEGIN ISOLATION LEVEL READ COMMITTED READ WRITE", connection);
            await begin.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // The caller records the original error.
        }
    }
}
