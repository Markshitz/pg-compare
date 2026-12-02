using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace PgCompare.Engine;

public static class Reports
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string Json(object report)
    {
        report = StripSpills(report);
        return JsonSerializer.Serialize(report, report.GetType(), JsonOptions);
    }

    public static string Csv(DataCompareResult data)
    {
        var builder = new StringBuilder();
        builder.AppendLine("schema,table,difference,key,column,source_value,destination_value");
        foreach (var table in data.Tables)
        {
            foreach (var row in table.Preview)
            {
                if (row.Columns.Count == 0)
                {
                    builder.AppendLine(string.Join(',',
                        CsvCell(table.MappedSchema), CsvCell(table.Table), CsvCell(row.Kind), CsvCell(row.Key), "", "", ""));
                    continue;
                }
                foreach (var column in row.Columns)
                {
                    builder.AppendLine(string.Join(',',
                        CsvCell(table.MappedSchema), CsvCell(table.Table), CsvCell(row.Kind), CsvCell(row.Key),
                        CsvCell(column.Column), CsvCell(column.Source), CsvCell(column.Destination)));
                }
            }
        }
        return builder.ToString();
    }

    public static string SqlScript(RepairPlan plan, IEnumerable<string> actionIds)
    {
        var selected = actionIds.ToHashSet(StringComparer.Ordinal);
        // The same dependency order the in-app Apply uses.
        var ordered = RepairApplier.Order(plan.Actions.Where(item => selected.Contains(item.Id)).ToList());
        var builder = new StringBuilder();
        builder.AppendLine("-- PG Compare reviewed repair script");
        builder.AppendLine("-- Generated " + plan.CreatedAt.ToString("O"));
        builder.AppendLine("-- Destination " + Comment(plan.Destination.Display));
        builder.AppendLine("-- Values below are from the comparison snapshot, not a re-read.");
        builder.AppendLine("-- The application itself rechecks destination keys and does not use ON CONFLICT DO NOTHING.");
        builder.AppendLine("-- Do not treat this file as rollback-safe if it contains setval.");
        builder.AppendLine("BEGIN;");
        foreach (var action in ordered.Where(item => item.Kind != RepairKind.UpdateChangedRows && item.Kind != RepairKind.AdvanceSequence))
        {
            builder.AppendLine();
            builder.AppendLine("-- " + Comment(action.Title));
            if (action.Kind == RepairKind.InsertMissingRows) AppendInsertPreview(builder, action);
            else if (!action.ApplySupported) builder.AppendLine("-- SKIPPED: " + Comment(action.BlockReason));
            else builder.AppendLine(action.SqlPreview);
        }
        builder.AppendLine("COMMIT;");
        builder.AppendLine("-- Sequence actions are intentionally outside the transaction:");
        foreach (var action in ordered.Where(item => item.Kind == RepairKind.AdvanceSequence))
        {
            builder.AppendLine("-- NOT ROLLBACK-SAFE");
            builder.AppendLine(action.SqlPreview);
        }
        return builder.ToString();
    }

    public static ScriptExport WriteReviewScripts(RepairPlan plan, IEnumerable<string> actionIds)
    {
        var selected = actionIds.ToHashSet(StringComparer.Ordinal);
        var chosen = plan.Actions.Where(item => selected.Contains(item.Id)).ToList();
        if (chosen.Count == 0)
            chosen = plan.Actions.Where(item => item.ApplySupported).ToList();
        chosen = RepairApplier.Order(chosen);

        var root = OperatingSystem.IsWindows() ? @"C:\temp\pgcompare" : "/tmp/pgcompare";
        var database = string.IsNullOrWhiteSpace(plan.Destination.Database) ? "destination" : plan.Destination.Database;
        var directory = Path.Combine(root, SafeToken(database) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(directory);

        // One numbered file per kind of change, in the order Apply runs them (schemas, tables, columns, data, indexes, constraints, ...).
        var files = new List<string>();
        var number = 0;
        foreach (var group in chosen.GroupBy(item => item.Kind))
        {
            number++;
            var path = Path.Combine(directory, SafeToken(number.ToString("00", CultureInfo.InvariantCulture) + "_" + group.Key) + ".sql");
            File.WriteAllText(path, RenderScript(plan, group.Key.ToString(), group.ToList()));
            files.Add(path);
        }

        var index = Path.Combine(directory, "_files.txt");
        File.WriteAllLines(index, new[]
        {
            "PG Compare wrote these review scripts. Nothing was executed.",
            "Run the files in numeric order: each file only depends on the files before it.",
            "Destination: " + plan.Destination.Display,
            "Directory: " + directory,
            "",
        }.Concat(files.Select(path => Path.GetFileName(path) ?? "script.sql")));
        files.Insert(0, index);
        return new ScriptExport { Directory = directory, Files = files };
    }

    private static string RenderScript(RepairPlan plan, string key, List<RepairAction> actions)
    {
        var builder = new StringBuilder();
        builder.AppendLine("-- PG Compare review script. Saving this file did not change either database.");
        builder.AppendLine("-- Destination: " + Comment(plan.Destination.Display));
        builder.AppendLine("-- Object: " + Comment(key));
        builder.AppendLine("-- Generated " + DateTimeOffset.Now.ToString("O"));
        builder.AppendLine("-- Read this before you apply anything. The source server is never modified.");
        builder.AppendLine("-- Row text is quoted from the comparison snapshot. Apply inside PG Compare re-reads the source and uses parameters.");
        builder.AppendLine();
        foreach (var action in actions)
        {
            builder.AppendLine("-- " + Comment(action.Title));
            foreach (var warning in action.Warnings) builder.AppendLine("-- " + Comment(warning));
            if (!action.ApplySupported)
            {
                builder.AppendLine("-- NOT INCLUDED: " + Comment(action.BlockReason));
                builder.AppendLine();
                continue;
            }
            if (action.Kind is RepairKind.InsertMissingRows or RepairKind.UpdateChangedRows)
                AppendRowScript(builder, action);
            else if (!string.IsNullOrWhiteSpace(action.SqlPreview))
                builder.AppendLine(action.SqlPreview.TrimEnd());
            builder.AppendLine();
        }
        return builder.ToString();
    }

    private static void AppendRowScript(StringBuilder builder, RepairAction action)
    {
        if (action.SpillFile is null || !File.Exists(action.SpillFile))
        {
            builder.AppendLine("-- No stored rows for this action.");
            if (!string.IsNullOrWhiteSpace(action.SqlPreview)) builder.AppendLine("-- " + Comment(action.SqlPreview));
            return;
        }
        var table = Ident.Qualify(action.TableSchema ?? "public", action.TableName ?? "unknown");
        var count = 0;
        foreach (var line in File.ReadLines(action.SpillFile))
        {
            var row = JsonSerializer.Deserialize<DataComparer.SpillRow>(line);
            if (row is null) continue;
            if (action.Kind == RepairKind.InsertMissingRows && row.Kind != "missing") continue;
            if (action.Kind == RepairKind.UpdateChangedRows && row.Kind != "changed") continue;
            var statement = action.Kind == RepairKind.InsertMissingRows ? InsertSql(table, row) : UpdateSql(table, row);
            if (statement is null)
            {
                builder.AppendLine("-- Row " + Comment(row.KeyDisplay) + " skipped: it has a value over 64 KiB that is only compared by digest. Use Apply inside PG Compare for this row.");
                continue;
            }
            if (statement.Length == 0) continue;
            builder.AppendLine(statement);
            count++;
        }
        builder.AppendLine("-- " + count + " statement(s).");
    }

    // Object names can contain line breaks, which would end a "--" comment and run the rest of the name as SQL.
    private static string Comment(string? value) => (value ?? "").Replace("\r", " ").Replace("\n", " ");

    private static void AppendInsertPreview(StringBuilder builder, RepairAction action)
    {
        builder.AppendLine("-- Row literals are preview-only in this script when a spill file is present.");
        if (action.SpillFile is null || !File.Exists(action.SpillFile))
        {
            builder.AppendLine("-- No stored rows. Use Apply inside PG Compare so values are parameterized and rechecked.");
            return;
        }
        var table = Ident.Qualify(action.TableSchema!, action.TableName!);
        foreach (var line in File.ReadLines(action.SpillFile).Take(50))
        {
            var row = JsonSerializer.Deserialize<DataComparer.SpillRow>(line);
            if (row is null || row.Kind != "missing") continue;
            var statement = InsertSql(table, row);
            if (statement is null)
                builder.AppendLine("-- Row " + Comment(row.KeyDisplay) + " skipped: it has a value over 64 KiB that is only compared by digest. Use Apply inside PG Compare for this row.");
            else if (statement.Length > 0)
                builder.AppendLine(statement);
        }
        builder.AppendLine("-- Script shows at most 50 rows. Apply uses parameterized commands for the full set.");
    }

    // Returns "" when the row has nothing to write, and null when a value is too large to export.
    private static string? InsertSql(string table, DataComparer.SpillRow row)
    {
        var usable = row.Columns.Where(item => string.IsNullOrEmpty(item.Generated)).ToList();
        if (usable.Count == 0) return "";
        var values = new List<string>();
        foreach (var item in usable)
        {
            var literal = Literal(item.TypeName, item.Source);
            if (literal is null) return null;
            values.Add(literal);
        }
        var overriding = usable.Any(item => item.Identity == "a") ? " OVERRIDING SYSTEM VALUE" : "";
        return "INSERT INTO " + table + " (" + string.Join(", ", usable.Select(item => Ident.Quote(item.Column))) + ")" + overriding + " VALUES (" + string.Join(", ", values) + ");";
    }

    private static string? UpdateSql(string table, DataComparer.SpillRow row)
    {
        var usable = row.Columns.Where(item => string.IsNullOrEmpty(item.Generated) && item.Identity != "a").ToList();
        if (usable.Count == 0 || row.Keys.Count == 0) return "";
        var sets = new List<string>();
        foreach (var item in usable)
        {
            var literal = Literal(item.TypeName, item.Source);
            if (literal is null) return null;
            sets.Add(Ident.Quote(item.Column) + " = " + literal);
        }
        var where = new List<string>();
        foreach (var key in row.Keys)
        {
            var literal = Literal(key.TypeName, key.Canonical);
            if (literal is null) return null;
            where.Add(Ident.Quote(key.Name) + " = " + literal);
        }
        return "UPDATE " + table + " SET " + string.Join(", ", sets) + " WHERE " + string.Join(" AND ", where) + ";";
    }

    // The spill file holds the canonical text form of each value. bytea is hex and floats are the hex of their binary
    // form, so those two must be converted before they are written as literals. Null means "too large to export".
    private static string? Literal(string? typeName, string? value)
    {
        if (value is null) return "NULL";
        if (value.StartsWith(Canonical.DigestPrefix, StringComparison.Ordinal)) return null;
        switch (typeName)
        {
            case "bytea":
                return "decode('" + value + "', 'hex')";
            case "float4":
            case "float8":
                if (value is "NaN" or "Infinity" or "-Infinity" or "0") return SqlText.QuoteLiteral(value);
                var bytes = Convert.FromHexString(value);
                if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
                return SqlText.QuoteLiteral(typeName == "float4"
                    ? BitConverter.ToSingle(bytes, 0).ToString("R", CultureInfo.InvariantCulture)
                    : BitConverter.ToDouble(bytes, 0).ToString("R", CultureInfo.InvariantCulture));
            default:
                return SqlText.QuoteLiteral(value);
        }
    }

    private static string SafeToken(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_').ToArray();
        var text = new string(chars).Trim('.', '_', '-');
        if (text.Length == 0) text = "script";
        return text.Length > 80 ? text[..80] : text;
    }

    public static string Html(SchemaCompareResult? schema, DataCompareResult? data, RepairPlan? plan, RepairExecutionReport? repair, DataCompareResult? verification)
    {
        var builder = new StringBuilder();
        builder.Append("""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>PG Compare report</title>
            <style>
            body{font-family:Georgia,serif;background:#f4f1ea;color:#142033;margin:2rem;line-height:1.45}
            h1,h2{font-family:"Segoe UI",sans-serif;font-weight:600}
            table{border-collapse:collapse;width:100%;background:#fff;margin:1rem 0}
            th,td{border:1px solid #d5d0c6;padding:.35rem .5rem;vertical-align:top;font-size:.92rem}
            th{background:#0e3a5d;color:#f4f1ea;text-align:left}
            .bad{color:#8e3b2f}.ok{color:#1d6b45}.warn{color:#8a5a12}
            code{font-family:Consolas,monospace}
            </style></head><body>
            """);
        builder.Append("<h1>PG Compare</h1>");
        builder.Append("<p>Source is the reference. Repairs, if any, were applied only to the destination. This report can include row values.</p>");
        if (schema is not null)
        {
            builder.Append("<h2>Schema</h2>");
            builder.Append("<p>" + E(schema.Verdict) + "</p>");
            builder.Append("<p>Source: " + E(schema.Source.Display) + "<br>Destination: " + E(schema.Destination.Display) + "</p>");
            builder.Append("<p>Started " + E(schema.StartedAt.ToString("O")) + " · ended " + E(schema.EndedAt.ToString("O")) + "</p>");
            AppendFindings(builder, schema.Findings);
        }
        if (data is not null)
        {
            builder.Append("<h2>Data · " + E(data.Mode.ToString()) + "</h2>");
            builder.Append("<p>" + E(data.Verdict) + "</p><p>" + E(data.ConsistencyNote) + "</p>");
            builder.Append("<table><tr><th>Table</th><th>Source</th><th>Destination</th><th>Match</th><th>Missing</th><th>Destination only</th><th>Changed</th><th>Completeness</th></tr>");
            foreach (var table in data.Tables)
            {
                builder.Append("<tr><td>" + E(table.MappedSchema + "." + table.Table) + "</td><td>" + table.SourceCount + "</td><td>" + table.DestinationCount +
                               "</td><td>" + table.Matching + "</td><td>" + table.MissingOnDestination + "</td><td>" + table.DestinationOnly +
                               "</td><td>" + table.Changed + "</td><td>" + E(table.Completeness.ToString()) + "</td></tr>");
            }
            builder.Append("</table>");
            if (data.Mode == DataCompareMode.Quick)
                builder.Append("<p class=\"warn\">Quick check counts or fingerprints do not prove exact equality.</p>");
        }
        if (plan is not null)
        {
            builder.Append("<h2>Repair plan</h2><ul>");
            foreach (var action in plan.Actions)
                builder.Append("<li>" + E(action.Title) + (action.ApplySupported ? "" : " — blocked: " + E(action.BlockReason)) + "</li>");
            builder.Append("</ul><p>" + E(plan.TransactionNote) + "</p><p>" + E(plan.BackupNote) + "</p>");
        }
        if (repair is not null)
        {
            builder.Append("<h2>Repair outcomes</h2><p>" + E(repair.Summary) + "</p><ul>");
            foreach (var outcome in repair.Outcomes)
                builder.Append("<li>" + E(outcome.Title) + " — " + E(outcome.Status) + " inserted " + outcome.Inserted + ", skipped " + outcome.Skipped + ", conflicted " + outcome.Conflicted + ", failed " + outcome.Failed + ", updated " + outcome.Updated + ", stale " + outcome.Stale + (outcome.Error is null ? "" : " — " + E(outcome.Error)) + "</li>");
            builder.Append("</ul>");
        }
        if (verification is not null)
        {
            builder.Append("<h2>Fresh verification</h2><p>" + E(verification.Verdict) + "</p>");
            builder.Append("<p class=\"warn\">Verification opens new snapshots. It is not a cross-server atomic guarantee.</p>");
        }
        builder.Append("</body></html>");
        return builder.ToString();
    }

    private static void AppendFindings(StringBuilder builder, List<Finding> findings)
    {
        builder.Append("<table><tr><th>Kind</th><th>Type</th><th>Object</th><th>Detail</th></tr>");
        foreach (var finding in findings.Where(item => item.Kind != FindingKind.Matching).Take(500))
        {
            builder.Append("<tr><td>" + E(finding.Kind.ToString()) + "</td><td>" + E(finding.ObjectType) + "</td><td>" +
                           E(finding.Schema + "." + (finding.Parent is null ? "" : finding.Parent + ".") + finding.Name) + "</td><td>" + E(finding.Detail) + "</td></tr>");
        }
        builder.Append("</table>");
        var hidden = findings.Count(item => item.Kind != FindingKind.Matching) - 500;
        if (hidden > 0) builder.Append("<p>Further differences omitted from the HTML table: " + hidden + ".</p>");
    }

    private static object StripSpills(object report) => report;

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");

    private static string CsvCell(string? value)
    {
        var text = value ?? "";
        if (text.Contains('"') || text.Contains(',') || text.Contains('\n') || text.Contains('\r'))
            return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return text;
    }
}
