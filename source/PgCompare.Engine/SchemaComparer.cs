using System.Security.Cryptography;
using System.Text;

namespace PgCompare.Engine;

public static class SchemaComparer
{
    public static SchemaCompareResult Compare(DatabaseInventory source, DatabaseInventory destination, CompareScope scope)
    {
        var started = DateTimeOffset.UtcNow;
        var findings = new List<Finding>();
        var warnings = new List<string>();
        warnings.AddRange(source.Failures.Select(item => "Source catalog: " + item));
        warnings.AddRange(destination.Failures.Select(item => "Destination catalog: " + item));
        if (source.Failures.Count > 0 || destination.Failures.Count > 0)
            warnings.Add("Catalog reads failed for one or more object classes. This comparison is incomplete and is not fully matched.");

        var map = scope.Map;
        findings.AddRange(CompareSchemas(source, destination, scope));
        findings.AddRange(CompareTables(source, destination, scope, map));
        findings.AddRange(CompareColumns(source, destination, scope, map));
        findings.AddRange(CompareConstraints(source, destination, scope, map));
        findings.AddRange(CompareIndexes(source, destination, scope, map));
        findings.AddRange(CompareSequences(source, destination, scope, map));
        findings.AddRange(CompareViews(source, destination, scope, map));
        findings.AddRange(CompareRoutines(source, destination, scope, map));
        findings.AddRange(CompareTriggers(source, destination, scope, map));
        findings.AddRange(ComparePolicies(source, destination, scope, map));
        findings.AddRange(CompareEnums(source, destination, scope, map));
        findings.AddRange(CompareExtensions(source, destination));
        findings.AddRange(CompareOwnersAndPrivileges(source, destination, scope, map));

        var counts = findings.GroupBy(item => item.Kind.ToString()).ToDictionary(group => group.Key, group => group.Count());
        var fully = findings.All(item => item.Kind == FindingKind.Matching) && source.Failures.Count == 0 && destination.Failures.Count == 0;
        if (findings.Any(item => item.Kind is FindingKind.Unsupported or FindingKind.Failed)) fully = false;
        var verdict = fully
            ? "Schema objects in scope match."
            : "Schema comparison is not fully matched. Review missing, different, unsupported, and failed objects before any repair.";

        return new SchemaCompareResult
        {
            StartedAt = started,
            EndedAt = DateTimeOffset.UtcNow,
            Source = source.Server,
            Destination = destination.Server,
            Scope = scope,
            Findings = findings,
            Fingerprint = Fingerprint(findings),
            FullyMatched = fully,
            Verdict = verdict,
            Warnings = warnings,
            Counts = counts,
        };
    }

    public static string Fingerprint(IEnumerable<Finding> findings)
    {
        // Sequence values are runtime state that changes with ordinary traffic. They are reported but must not make a plan stale.
        var lines = findings
            .Where(item => item.ObjectType != "sequence-value")
            .OrderBy(item => item.ObjectId, StringComparer.Ordinal)
            .Select(item => string.Join('\u001f', item.ObjectId, item.Kind, item.SourceDefinition, item.DestinationDefinition));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return Convert.ToHexString(bytes);
    }

    private static IEnumerable<Finding> CompareSchemas(DatabaseInventory source, DatabaseInventory destination, CompareScope scope)
    {
        var dest = destination.Schemas.ToHashSet(StringComparer.Ordinal);
        var mappedSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var schema in scope.Schemas)
        {
            var target = scope.Map(schema);
            mappedSources.Add(target);
            if (!source.Schemas.Contains(schema))
            {
                yield return Fail("schema", schema, schema, null, "The source schema is not visible to this role.");
                continue;
            }
            if (!dest.Contains(target))
            {
                yield return New("schema", target, schema, null, FindingKind.MissingOnDestination, schema, null, "Schema is missing from the destination.", repairable: true);
            }
            else
            {
                yield return New("schema", target, schema, null, FindingKind.Matching, schema, target, null, false);
            }
        }
        foreach (var schema in destination.Schemas.Where(scope.Schemas.Select(scope.Map).Contains) )
        {
            // destination-only is reported for mapped target schemas that have no source.
        }
        var sourceTargets = scope.Schemas.Select(scope.Map).ToHashSet(StringComparer.Ordinal);
        foreach (var schema in destination.Schemas)
        {
            if (!sourceTargets.Contains(schema) && scope.Schemas.Contains(schema))
            {
                yield return New("schema", schema, schema, null, FindingKind.DestinationOnly, null, schema, "Schema exists only on the destination. It will not be dropped.", false);
            }
        }
    }

    private static IEnumerable<Finding> CompareTables(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        var destTables = destination.Tables.ToDictionary(table => Key(table.Schema, table.Name));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in source.Tables.Where(table => scope.Schemas.Contains(table.Schema)))
        {
            var mapped = map(table.Schema);
            var id = Key(mapped, table.Name);
            seen.Add(id);
            if (!destTables.TryGetValue(id, out var other))
            {
                var repairable = table.IsOrdinaryTable;
                yield return New("table", mapped, table.Name, null,
                    FindingKind.MissingOnDestination,
                    DescribeTable(table), null,
                    repairable ? "Ordinary table is missing from the destination." : "Table is missing. Only ordinary tables can be created by repair.",
                    repairable);
                continue;
            }
            if (table.Kind != other.Kind || table.IsPartition != other.IsPartition)
            {
                yield return New("table", mapped, table.Name, null, FindingKind.Different, DescribeTable(table), DescribeTable(other), "Relation kind differs.", false);
                continue;
            }
            if (table.IsPartitioned || table.IsPartition)
            {
                yield return New("table", mapped, table.Name, null, FindingKind.Unsupported, DescribeTable(table), DescribeTable(other),
                    "Partitioned tables and partitions are inventoried, but this release does not data-compare them (that would double-count parent and child rows). Structure is shown and is not treated as fully matched.",
                    false);
                continue;
            }
            if (table.IsForeign)
            {
                yield return New("table", mapped, table.Name, null, FindingKind.Unsupported, DescribeTable(table), DescribeTable(other),
                    "Foreign tables are report-only. Their remote data is not compared.", false);
                continue;
            }
            if (!table.SelectGranted || !other.SelectGranted)
            {
                yield return New("table", mapped, table.Name, null, FindingKind.Failed, null, null,
                    "SELECT privilege is missing on one side. Inaccessible data is not reported as a match.", false);
                continue;
            }
            yield return New("table", mapped, table.Name, null, FindingKind.Matching, DescribeTable(table), DescribeTable(other), null, false);
        }
        foreach (var table in destination.Tables.Where(table => scope.Schemas.Select(map).Contains(table.Schema)))
        {
            var id = Key(table.Schema, table.Name);
            if (seen.Contains(id)) continue;
            yield return New("table", table.Schema, table.Name, null, FindingKind.DestinationOnly, null, DescribeTable(table),
                "Relation exists only on the destination. It will not be dropped.", false);
        }
    }

    private static IEnumerable<Finding> CompareColumns(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        var destCols = destination.Tables.SelectMany(table => table.Columns)
            .ToDictionary(column => Key(column.Schema, column.Table, column.Name));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in source.Tables.Where(table => scope.Schemas.Contains(table.Schema)).SelectMany(table => table.Columns))
        {
            var mapped = map(column.Schema);
            var id = Key(mapped, column.Table, column.Name);
            seen.Add(id);
            var parent = column.Table;
            if (!destCols.TryGetValue(id, out var other))
            {
                var tableMissing = !destination.Tables.Any(table => table.Schema == mapped && table.Name == column.Table);
                yield return New("column", mapped, column.Name, parent, FindingKind.MissingOnDestination, column.Signature, null,
                    tableMissing ? "Column belongs to a missing table." : "Column is missing from the destination table.",
                    repairable: !tableMissing);
                continue;
            }
            if (column.TypeType == 'c' || column.TypeType == 'd')
            {
                yield return New("column", mapped, column.Name, parent, FindingKind.Unsupported, column.Signature, other.Signature,
                    "Composite types and domains are report-only in this release.", false);
                continue;
            }
            if (!string.Equals(column.Signature, other.Signature, StringComparison.Ordinal))
            {
                yield return New("column", mapped, column.Name, parent, FindingKind.Different, column.Signature, other.Signature,
                    "Type, nullability, identity, generated expression, default, or collation differs.", false);
            }
            else
            {
                yield return New("column", mapped, column.Name, parent, FindingKind.Matching, column.Signature, other.Signature, null, false);
            }
        }
        foreach (var column in destination.Tables.Where(table => scope.Schemas.Select(map).Contains(table.Schema)).SelectMany(table => table.Columns))
        {
            var id = Key(column.Schema, column.Table, column.Name);
            if (!seen.Contains(id))
                yield return New("column", column.Schema, column.Name, column.Table, FindingKind.DestinationOnly, null, column.Signature,
                    "Column exists only on the destination. It will not be dropped.", false);
        }
    }

    private static IEnumerable<Finding> CompareConstraints(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        return CompareNamed(
            source.Constraints.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Constraints.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Table, item.Name),
            item => Key(item.Schema, item.Table, item.Name),
            item => map(item.Schema),
            item => item.Table,
            item => item.Name,
            "constraint",
            item => Rewrite(item.Definition, item.Schema, map(item.Schema)),
            item => item.Definition,
            repairableWhenMissing: item => item.Type is 'p' or 'u' or 'c' or 'f');
    }

    private static IEnumerable<Finding> CompareIndexes(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        return CompareNamed(
            source.Indexes.Where(item => scope.Schemas.Contains(item.Schema) && !item.BacksConstraint),
            destination.Indexes.Where(item => scope.Schemas.Select(map).Contains(item.Schema) && !item.BacksConstraint),
            item => Key(map(item.Schema), item.Table, item.Name),
            item => Key(item.Schema, item.Table, item.Name),
            item => map(item.Schema),
            item => item.Table,
            item => item.Name,
            "index",
            item => Rewrite(item.Definition + (item.NullsNotDistinct ? " NULLS NOT DISTINCT" : ""), item.Schema, map(item.Schema)),
            item => item.Definition + (item.NullsNotDistinct ? " NULLS NOT DISTINCT" : ""),
            repairableWhenMissing: _ => true);
    }

    private static IEnumerable<Finding> CompareSequences(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        var structural = CompareNamed(
            source.Sequences.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Sequences.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Name),
            item => Key(item.Schema, item.Name),
            item => map(item.Schema),
            item => null,
            item => item.Name,
            "sequence",
            item => item.DefinitionSignature,
            item => item.DefinitionSignature,
            repairableWhenMissing: _ => false);
        foreach (var finding in structural) yield return finding;

        var dest = destination.Sequences.ToDictionary(item => Key(item.Schema, item.Name));
        foreach (var sequence in source.Sequences.Where(item => scope.Schemas.Contains(item.Schema)))
        {
            var id = Key(map(sequence.Schema), sequence.Name);
            if (!dest.TryGetValue(id, out var other)) continue;
            if (sequence.LastValue != other.LastValue)
            {
                yield return New("sequence-value", map(sequence.Schema), sequence.Name, null, FindingKind.Different,
                    sequence.LastValue, other.LastValue,
                    "Current sequence values differ. This is reported separately from the sequence definition and is not applied unless you explicitly opt in. setval is not rolled back with ordinary table changes, and PG Compare will never lower a sequence.",
                    repairable: false, reportOnly: true);
            }
        }
    }

    private static IEnumerable<Finding> CompareViews(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        foreach (var finding in CompareNamed(
            source.Views.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Views.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Name),
            item => Key(item.Schema, item.Name),
            item => map(item.Schema),
            item => null,
            item => item.Name,
            "view",
            item => (item.Materialized ? "m:" : "v:") + SqlText.Normalize(Rewrite(item.Definition, item.Schema, map(item.Schema))),
            item => (item.Materialized ? "m:" : "v:") + SqlText.Normalize(item.Definition),
            _ => false))
        {
            yield return finding;
        }
        foreach (var view in source.Views.Where(item => scope.Schemas.Contains(item.Schema) && item.Materialized))
        {
            yield return New("materialized-view-data", map(view.Schema), view.Name, null, FindingKind.Unsupported, null, null,
                "Materialized view contents are not compared in this release. Definition comparison above does not prove the stored rows match.", false);
        }
    }

    private static IEnumerable<Finding> CompareRoutines(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        Finding Build(RoutineInfo item, bool sourceSide) 
        {
            var schema = sourceSide ? map(item.Schema) : item.Schema;
            var definition = item.SupportedLanguage ? SqlText.Normalize(Rewrite(item.Definition, item.Schema, schema)) : null;
            return new Finding
            {
                ObjectType = "routine",
                Schema = schema,
                Name = item.Name + "(" + item.IdentityArguments + ")",
                ObjectId = "routine|" + Key(schema, item.Name, item.IdentityArguments),
                SourceDefinition = sourceSide ? definition ?? item.Language : null,
                DestinationDefinition = sourceSide ? null : definition ?? item.Language,
                Detail = item.SupportedLanguage ? null : $"Language {item.Language} is report-only. Signature equality is not treated as a semantic match.",
                Kind = item.SupportedLanguage ? FindingKind.Matching : FindingKind.Unsupported,
                ReportOnly = true,
            };
        }

        var left = source.Routines.Where(item => scope.Schemas.Contains(item.Schema)).Select(item => Build(item, true)).ToList();
        var right = destination.Routines.Where(item => scope.Schemas.Select(map).Contains(item.Schema))
            .Select(item => Build(item, false)).ToDictionary(item => item.ObjectId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in left)
        {
            seen.Add(item.ObjectId);
            if (!right.TryGetValue(item.ObjectId, out var other))
            {
                yield return Copy(item, FindingKind.MissingOnDestination, item.SourceDefinition, null, "Routine is missing from the destination. Creation is report-only in this release.");
                continue;
            }
            if (item.Kind == FindingKind.Unsupported || other.Kind == FindingKind.Unsupported)
            {
                yield return Copy(item, FindingKind.Unsupported, item.SourceDefinition, other.DestinationDefinition, item.Detail);
                continue;
            }
            if (!string.Equals(item.SourceDefinition, other.DestinationDefinition, StringComparison.Ordinal))
                yield return Copy(item, FindingKind.Different, item.SourceDefinition, other.DestinationDefinition, "Normalized CREATE text differs. This is not a claim of semantic equality beyond that text.");
            else
                yield return Copy(item, FindingKind.Matching, item.SourceDefinition, other.DestinationDefinition, "Definitions match after trimming trailing whitespace. This does not prove semantic equivalence beyond the stored text.");
        }
        foreach (var item in right.Values.Where(item => !seen.Contains(item.ObjectId)))
            yield return Copy(item, FindingKind.DestinationOnly, null, item.DestinationDefinition, "Routine exists only on the destination. It will not be dropped.");
    }

    private static IEnumerable<Finding> CompareTriggers(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map) =>
        CompareNamed(
            source.Triggers.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Triggers.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Table, item.Name),
            item => Key(item.Schema, item.Table, item.Name),
            item => map(item.Schema),
            item => item.Table,
            item => item.Name,
            "trigger",
            item => SqlText.Normalize(Rewrite(item.Definition, item.Schema, map(item.Schema))) + "|" + item.Enabled,
            item => SqlText.Normalize(item.Definition) + "|" + item.Enabled,
            _ => false);

    private static IEnumerable<Finding> ComparePolicies(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map) =>
        CompareNamed(
            source.Policies.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Policies.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Table, item.Name, item.Command),
            item => Key(item.Schema, item.Table, item.Name, item.Command),
            item => map(item.Schema),
            item => item.Table,
            item => item.Name,
            "policy",
            item => item.Command + "|" + item.UsingExpression + "|" + item.CheckExpression,
            item => item.Command + "|" + item.UsingExpression + "|" + item.CheckExpression,
            _ => false,
            reportOnly: true,
            detail: "Row-level security policies are report-only and are never disabled or rewritten by repair.");

    private static IEnumerable<Finding> CompareEnums(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map) =>
        CompareNamed(
            source.Enums.Where(item => scope.Schemas.Contains(item.Schema)),
            destination.Enums.Where(item => scope.Schemas.Select(map).Contains(item.Schema)),
            item => Key(map(item.Schema), item.Name),
            item => Key(item.Schema, item.Name),
            item => map(item.Schema),
            _ => null,
            item => item.Name,
            "enum",
            item => item.Labels,
            item => item.Labels,
            _ => false,
            reportOnly: true,
            detail: "Enum labels are report-only. Repair will not create types.");

    private static IEnumerable<Finding> CompareExtensions(DatabaseInventory source, DatabaseInventory destination)
    {
        var right = destination.Extensions.ToDictionary(item => item.Name);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in source.Extensions)
        {
            seen.Add(item.Name);
            if (!right.TryGetValue(item.Name, out var other))
            {
                yield return New("extension", "", item.Name, null, FindingKind.MissingOnDestination, item.Version, null,
                    "Extension is missing. Repair will not install extensions.", false, reportOnly: true);
            }
            else if (item.Version != other.Version)
            {
                yield return New("extension", "", item.Name, null, FindingKind.Different, item.Version, other.Version,
                    "Extension versions differ. Report-only.", false, reportOnly: true);
            }
            else
            {
                yield return New("extension", "", item.Name, null, FindingKind.Matching, item.Version, other.Version, "Report-only.", false, reportOnly: true);
            }
        }
        foreach (var item in destination.Extensions.Where(item => !seen.Contains(item.Name)))
            yield return New("extension", "", item.Name, null, FindingKind.DestinationOnly, null, item.Version, "Extension exists only on the destination. Report-only.", false, reportOnly: true);
    }

    private static IEnumerable<Finding> CompareOwnersAndPrivileges(DatabaseInventory source, DatabaseInventory destination, CompareScope scope, Func<string, string> map)
    {
        var dest = destination.Tables.ToDictionary(table => Key(table.Schema, table.Name));
        foreach (var table in source.Tables.Where(table => scope.Schemas.Contains(table.Schema) && table.IsOrdinaryTable))
        {
            var mapped = map(table.Schema);
            if (!dest.TryGetValue(Key(mapped, table.Name), out var other)) continue;
            if (!string.Equals(table.Owner, other.Owner, StringComparison.Ordinal))
            {
                yield return New("owner", mapped, table.Name, table.Name, FindingKind.Different, table.Owner, other.Owner,
                    "Owner differs. Report-only; repair does not change ownership.", false, reportOnly: true);
            }
            if (!string.Equals(table.Acl ?? "", other.Acl ?? "", StringComparison.Ordinal))
            {
                yield return New("privilege", mapped, table.Name, table.Name, FindingKind.Different, table.Acl, other.Acl,
                    "ACL text differs. Report-only; privileges are not granted or revoked by repair.", false, reportOnly: true);
            }
        }
    }

    private static IEnumerable<Finding> CompareNamed<T>(
        IEnumerable<T> source,
        IEnumerable<T> destination,
        Func<T, string> sourceKey,
        Func<T, string> destKey,
        Func<T, string> schema,
        Func<T, string?> parent,
        Func<T, string> name,
        string type,
        Func<T, string?> sourceDef,
        Func<T, string?> destDef,
        Func<T, bool> repairableWhenMissing,
        bool reportOnly = false,
        string? detail = null)
    {
        var right = destination.ToDictionary(destKey);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in source)
        {
            var key = sourceKey(item);
            seen.Add(key);
            var itemSchema = schema(item);
            if (!right.TryGetValue(key, out var other))
            {
                yield return New(type, itemSchema, name(item), parent(item), FindingKind.MissingOnDestination, sourceDef(item), null,
                    detail ?? "Missing from the destination.", repairableWhenMissing(item), reportOnly || !repairableWhenMissing(item));
                continue;
            }
            var leftText = sourceDef(item);
            var rightText = destDef(other);
            if (!string.Equals(leftText, rightText, StringComparison.Ordinal))
                yield return New(type, itemSchema, name(item), parent(item), FindingKind.Different, leftText, rightText, detail ?? "Definition differs.", false, reportOnly);
            else
                yield return New(type, itemSchema, name(item), parent(item), FindingKind.Matching, leftText, rightText, detail, false, reportOnly);
        }
        foreach (var item in destination)
        {
            var key = destKey(item);
            if (seen.Contains(key)) continue;
            yield return New(type, schema(item), name(item), parent(item), FindingKind.DestinationOnly, null, destDef(item),
                "Exists only on the destination. It will not be dropped.", false, true);
        }
    }

    private static Finding Copy(Finding finding, FindingKind kind, string? source, string? destination, string? detail) => new()
    {
        ObjectType = finding.ObjectType,
        Schema = finding.Schema,
        Name = finding.Name,
        Parent = finding.Parent,
        ObjectId = finding.ObjectId,
        Kind = kind,
        SourceDefinition = source,
        DestinationDefinition = destination,
        Detail = detail,
        ReportOnly = true,
        Repairable = false,
    };

    private static Finding Fail(string type, string schema, string name, string? parent, string detail) =>
        New(type, schema, name, parent, FindingKind.Failed, null, null, detail, false);

    private static Finding New(string type, string schema, string name, string? parent, FindingKind kind, string? source, string? destination, string? detail, bool repairable, bool reportOnly = false) => new()
    {
        ObjectType = type,
        Schema = schema,
        Name = name,
        Parent = parent,
        ObjectId = type + "|" + Key(schema, parent ?? "", name),
        Kind = kind,
        SourceDefinition = source,
        DestinationDefinition = destination,
        Detail = detail,
        Repairable = repairable && kind == FindingKind.MissingOnDestination,
        ReportOnly = reportOnly || !repairable,
    };

    private static string DescribeTable(TableInfo table) =>
        $"{table.Kind}{(table.IsPartition ? " partition" : "")} owner={table.Owner} persist={table.Persistence} partition={table.PartitionKey}";

    private static string Rewrite(string? definition, string from, string to) =>
        Ident.RewriteSchema(definition ?? "", from, to);

    private static string Key(params string?[] parts) => string.Join("\u001f", parts.Select(part => part ?? ""));
}
