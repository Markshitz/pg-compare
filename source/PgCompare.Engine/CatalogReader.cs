using Npgsql;

namespace PgCompare.Engine;

public static class CatalogReader
{
    public static async Task<List<string>> ListDatabasesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT datname
            FROM pg_catalog.pg_database
            WHERE datallowconn
              AND NOT datistemplate
            ORDER BY 1
            """;
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    public static async Task<List<string>> ListUserSchemasAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname
            FROM pg_catalog.pg_namespace n
            WHERE n.nspname <> 'pg_catalog'
              AND n.nspname <> 'information_schema'
              AND n.nspname NOT LIKE 'pg_toast%'
              AND n.nspname NOT LIKE 'pg_temp_%'
            ORDER BY 1
            """;
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    public static async Task<DatabaseInventory> ReadAsync(
        PgSession session,
        IReadOnlyList<string> schemas,
        CancellationToken cancellationToken)
    {
        var inventory = new DatabaseInventory { Server = session.Identity, Schemas = schemas.ToList() };
        if (schemas.Count == 0) return inventory;
        var connection = session.Connection;
        Task Try(DatabaseInventory target, string area, Func<Task> action) => TryAsync(connection, target, area, action);
        await Try(inventory, "schemas", () => ReadExistingSchemasAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "tables", () => ReadTablesAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "columns", () => ReadColumnsAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "constraints", () => ReadConstraintsAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "indexes", () => ReadIndexesAsync(connection, inventory, schemas, session.Identity.MajorVersion, cancellationToken));
        await Try(inventory, "sequences", () => ReadSequencesAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "routines", () => ReadRoutinesAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "triggers", () => ReadTriggersAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "views", () => ReadViewsAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "policies", () => ReadPoliciesAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "enums", () => ReadEnumsAsync(connection, inventory, schemas, cancellationToken));
        await Try(inventory, "extensions", () => ReadExtensionsAsync(connection, inventory, cancellationToken));
        return inventory;
    }

    // The session is one open transaction, and a failed query aborts it. A savepoint per area keeps one failure from
    // turning every following area into a "current transaction is aborted" failure.
    private static async Task TryAsync(NpgsqlConnection connection, DatabaseInventory inventory, string area, Func<Task> action)
    {
        try
        {
            await using (var save = new NpgsqlCommand("SAVEPOINT pgcmp_area", connection))
                await save.ExecuteNonQueryAsync();
            await action();
            await using var release = new NpgsqlCommand("RELEASE SAVEPOINT pgcmp_area", connection);
            await release.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            inventory.Failures.Add($"{area}: {PgErrors.Describe(ex)}");
            try
            {
                await using var back = new NpgsqlCommand("ROLLBACK TO SAVEPOINT pgcmp_area", connection);
                await back.ExecuteNonQueryAsync();
            }
            catch
            {
                // The connection is unusable; the failure above is already recorded.
            }
        }
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection connection, string sql, IReadOnlyList<string> schemas)
    {
        var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        cmd.Parameters.AddWithValue("schemas", schemas.ToArray());
        return cmd;
    }

    // Inventory.Schemas starts as the requested names. Replace it with the ones that really exist, so a schema that is
    // missing on one side is reported as missing instead of silently matching.
    private static async Task ReadExistingSchemasAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname
            FROM pg_catalog.pg_namespace n
            WHERE n.nspname = ANY(@schemas)
            ORDER BY 1
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var existing = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) existing.Add(reader.GetString(0));
        inventory.Schemas = existing;
    }

    private static async Task ReadTablesAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname,
                   c.relname,
                   c.relkind,
                   c.relispartition,
                   c.relpersistence,
                   c.relrowsecurity,
                   c.relforcerowsecurity,
                   pg_catalog.pg_get_userbyid(c.relowner),
                   c.relacl::text,
                   CASE WHEN c.relkind = 'p' THEN pg_catalog.pg_get_partkeydef(c.oid) ELSE NULL END,
                   pg_catalog.has_table_privilege(current_user, c.oid, 'SELECT')
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = ANY(@schemas)
              AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Tables.Add(new TableInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Kind = Convert.ToChar(reader.GetValue(2)),
                IsPartition = reader.GetBoolean(3),
                Persistence = Convert.ToChar(reader.GetValue(4)),
                RowSecurity = reader.GetBoolean(5),
                ForceRowSecurity = reader.GetBoolean(6),
                Owner = reader.GetString(7),
                Acl = reader.IsDBNull(8) ? null : reader.GetString(8),
                PartitionKey = reader.IsDBNull(9) ? null : reader.GetString(9),
                SelectGranted = reader.GetBoolean(10),
            });
        }
    }

    private static async Task ReadColumnsAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname,
                   c.relname,
                   a.attname,
                   a.attnum,
                   pg_catalog.format_type(a.atttypid, a.atttypmod),
                   t.typname,
                   t.typcategory,
                   t.typtype,
                   et.typname,
                   a.attnotnull,
                   a.attidentity,
                   a.attgenerated,
                   pg_catalog.pg_get_expr(ad.adbin, ad.adrelid),
                   col.collname,
                   a.attcollation <> t.typcollation AND a.attcollation <> 0
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_catalog.pg_type et ON et.oid = t.typelem
            LEFT JOIN pg_catalog.pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
            LEFT JOIN pg_catalog.pg_collation col ON col.oid = a.attcollation
            WHERE n.nspname = ANY(@schemas)
              AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND a.attnum > 0
              AND NOT a.attisdropped
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2, a.attnum
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var byTable = inventory.Tables.ToDictionary(table => table.Schema + "\u001f" + table.Name);
        while (await reader.ReadAsync(cancellationToken))
        {
            var column = new ColumnInfo
            {
                Schema = reader.GetString(0),
                Table = reader.GetString(1),
                Name = reader.GetString(2),
                Position = reader.GetInt32(3),
                FormattedType = reader.GetString(4),
                TypeName = reader.GetString(5),
                TypeCategory = reader.GetValue(6)?.ToString() ?? "",
                TypeType = Convert.ToChar(reader.GetValue(7)),
                ElementTypeName = reader.IsDBNull(8) ? null : reader.GetString(8),
                NotNull = reader.GetBoolean(9),
                Identity = CharText(reader, 10),
                Generated = CharText(reader, 11),
                DefaultExpression = reader.IsDBNull(12) ? null : reader.GetString(12),
                Collation = reader.IsDBNull(13) ? null : reader.GetString(13),
                NonDefaultCollation = !reader.IsDBNull(14) && reader.GetBoolean(14),
            };
            if (byTable.TryGetValue(column.Schema + "\u001f" + column.Table, out var table))
                table.Columns.Add(column);
        }
    }

    private static async Task ReadConstraintsAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname,
                   c.relname,
                   con.conname,
                   con.contype,
                   pg_catalog.pg_get_constraintdef(con.oid, true),
                   con.convalidated,
                   rn.nspname,
                   rc.relname,
                   con.condeferrable,
                   con.condeferred,
                   (
                     SELECT COALESCE(array_agg(a.attname ORDER BY u.ord), ARRAY[]::name[])
                     FROM unnest(con.conkey) WITH ORDINALITY AS u(attnum, ord)
                     JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = u.attnum
                   )
            FROM pg_catalog.pg_constraint con
            JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_catalog.pg_class rc ON rc.oid = con.confrelid
            LEFT JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace
            WHERE n.nspname = ANY(@schemas)
              AND con.contype IN ('p', 'u', 'f', 'c')
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2, 3
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Constraints.Add(new ConstraintInfo
            {
                Schema = reader.GetString(0),
                Table = reader.GetString(1),
                Name = reader.GetString(2),
                Type = Convert.ToChar(reader.GetValue(3)),
                Definition = reader.GetString(4),
                Validated = reader.GetBoolean(5),
                ReferencedSchema = reader.IsDBNull(6) ? null : reader.GetString(6),
                ReferencedTable = reader.IsDBNull(7) ? null : reader.GetString(7),
                Deferrable = reader.GetBoolean(8),
                Deferred = reader.GetBoolean(9),
                Columns = reader.IsDBNull(10) ? [] : reader.GetFieldValue<string[]>(10).ToList(),
            });
        }
    }

    private static async Task ReadIndexesAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, int major, CancellationToken cancellationToken)
    {
        var nulls = major >= 15 ? "ix.indnullsnotdistinct" : "false";
        var sql = $"""
            SELECT n.nspname,
                   t.relname,
                   i.relname,
                   pg_catalog.pg_get_indexdef(ix.indexrelid),
                   ix.indisunique,
                   ix.indisprimary,
                   ix.indpred IS NOT NULL,
                   EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con WHERE con.conindid = ix.indexrelid AND con.conrelid = ix.indrelid),
                   {nulls},
                   (
                     SELECT COALESCE(array_agg(a.attname ORDER BY u.ord), ARRAY[]::name[])
                     FROM unnest(ix.indkey) WITH ORDINALITY AS u(attnum, ord)
                     JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = u.attnum AND u.attnum > 0
                   ),
                   EXISTS (SELECT 1 FROM unnest(ix.indkey) AS u(attnum) WHERE u.attnum = 0)
            FROM pg_catalog.pg_index ix
            JOIN pg_catalog.pg_class i ON i.oid = ix.indexrelid
            JOIN pg_catalog.pg_class t ON t.oid = ix.indrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = t.oid AND d.deptype = 'e')
            ORDER BY 1, 2, 3
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Indexes.Add(new IndexInfo
            {
                Schema = reader.GetString(0),
                Table = reader.GetString(1),
                Name = reader.GetString(2),
                Definition = reader.GetString(3),
                Unique = reader.GetBoolean(4),
                Primary = reader.GetBoolean(5),
                Partial = reader.GetBoolean(6),
                BacksConstraint = reader.GetBoolean(7),
                NullsNotDistinct = reader.GetBoolean(8),
                Columns = reader.IsDBNull(9) ? [] : reader.GetFieldValue<string[]>(9).ToList(),
                HasExpressions = reader.GetBoolean(10),
            });
        }
    }

    private static async Task ReadSequencesAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT schemaname, sequencename, sequenceowner, data_type::text,
                   start_value::text, min_value::text, max_value::text, increment_by::text,
                   cycle, cache_size::text, last_value::text
            FROM pg_catalog.pg_sequences
            WHERE schemaname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.deptype = 'e' AND d.objid = pg_catalog.format('%I.%I', schemaname, sequencename)::pg_catalog.regclass)
            ORDER BY 1, 2
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Sequences.Add(new SequenceInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Owner = reader.IsDBNull(2) ? null : reader.GetString(2),
                DataType = reader.IsDBNull(3) ? null : reader.GetString(3),
                StartValue = reader.IsDBNull(4) ? null : reader.GetString(4),
                MinValue = reader.IsDBNull(5) ? null : reader.GetString(5),
                MaxValue = reader.IsDBNull(6) ? null : reader.GetString(6),
                Increment = reader.IsDBNull(7) ? null : reader.GetString(7),
                Cycle = !reader.IsDBNull(8) && reader.GetBoolean(8),
                Cache = reader.IsDBNull(9) ? null : reader.GetString(9),
                LastValue = reader.IsDBNull(10) ? null : reader.GetString(10),
            });
        }
        await reader.DisposeAsync();

        const string owned = """
            SELECT ns.nspname, s.relname, tn.nspname, t.relname, a.attname
            FROM pg_catalog.pg_class s
            JOIN pg_catalog.pg_namespace ns ON ns.oid = s.relnamespace
            JOIN pg_catalog.pg_depend d ON d.objid = s.oid AND d.deptype IN ('a', 'i')
            JOIN pg_catalog.pg_class t ON t.oid = d.refobjid
            JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid
            JOIN pg_catalog.pg_namespace tn ON tn.oid = t.relnamespace
            WHERE s.relkind = 'S' AND ns.nspname = ANY(@schemas)
            """;
        await using var ownerCmd = Cmd(connection, owned, schemas);
        await using var ownerReader = await ownerCmd.ExecuteReaderAsync(cancellationToken);
        var byName = inventory.Sequences.ToDictionary(item => item.Schema + "\u001f" + item.Name);
        while (await ownerReader.ReadAsync(cancellationToken))
        {
            if (byName.TryGetValue(ownerReader.GetString(0) + "\u001f" + ownerReader.GetString(1), out var sequence))
            {
                sequence.OwnedSchema = ownerReader.GetString(2);
                sequence.OwnedTable = ownerReader.GetString(3);
                sequence.OwnedColumn = ownerReader.GetString(4);
            }
        }
    }

    private static async Task ReadRoutinesAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname,
                   p.proname,
                   p.prokind,
                   pg_catalog.pg_get_function_identity_arguments(p.oid),
                   pg_catalog.pg_get_function_result(p.oid),
                   l.lanname,
                   CASE
                     WHEN p.prokind IN ('f', 'p', 'w') AND l.lanname IN ('sql', 'plpgsql')
                     THEN pg_catalog.pg_get_functiondef(p.oid)
                     ELSE NULL
                   END
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            JOIN pg_catalog.pg_language l ON l.oid = p.prolang
            WHERE n.nspname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass AND d.objid = p.oid AND d.deptype = 'e')
            ORDER BY 1, 2, 4
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var language = reader.GetString(5);
            inventory.Routines.Add(new RoutineInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Kind = Convert.ToChar(reader.GetValue(2)),
                IdentityArguments = reader.GetString(3),
                Result = reader.IsDBNull(4) ? null : reader.GetString(4),
                Language = language,
                Definition = reader.IsDBNull(6) ? null : reader.GetString(6),
                SupportedLanguage = language is "sql" or "plpgsql",
            });
        }
    }

    private static async Task ReadTriggersAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname, c.relname, t.tgname, pg_catalog.pg_get_triggerdef(t.oid, true), t.tgenabled::text
            FROM pg_catalog.pg_trigger t
            JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE NOT t.tgisinternal
              AND n.nspname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2, 3
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Triggers.Add(new TriggerInfo
            {
                Schema = reader.GetString(0),
                Table = reader.GetString(1),
                Name = reader.GetString(2),
                Definition = reader.GetString(3),
                Enabled = reader.GetString(4),
            });
        }
    }

    private static async Task ReadViewsAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname, c.relname, c.relkind = 'm', pg_catalog.pg_get_viewdef(c.oid, true)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = ANY(@schemas)
              AND c.relkind IN ('v', 'm')
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Views.Add(new ViewInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Materialized = reader.GetBoolean(2),
                Definition = reader.GetString(3),
            });
        }
    }

    private static async Task ReadPoliciesAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname,
                   c.relname,
                   pol.polname,
                   pol.polcmd::text,
                   pg_catalog.pg_get_expr(pol.polqual, pol.polrelid),
                   pg_catalog.pg_get_expr(pol.polwithcheck, pol.polrelid)
            FROM pg_catalog.pg_policy pol
            JOIN pg_catalog.pg_class c ON c.oid = pol.polrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY 1, 2, 3
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Policies.Add(new PolicyInfo
            {
                Schema = reader.GetString(0),
                Table = reader.GetString(1),
                Name = reader.GetString(2),
                Command = reader.GetString(3),
                UsingExpression = reader.IsDBNull(4) ? null : reader.GetString(4),
                CheckExpression = reader.IsDBNull(5) ? null : reader.GetString(5),
            });
        }
    }

    private static async Task ReadEnumsAsync(NpgsqlConnection connection, DatabaseInventory inventory, IReadOnlyList<string> schemas, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT n.nspname, t.typname, string_agg(e.enumlabel, E'\n' ORDER BY e.enumsortorder)
            FROM pg_catalog.pg_type t
            JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace
            JOIN pg_catalog.pg_enum e ON e.enumtypid = t.oid
            WHERE n.nspname = ANY(@schemas)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_type'::pg_catalog.regclass AND d.objid = t.oid AND d.deptype = 'e')
            GROUP BY 1, 2
            ORDER BY 1, 2
            """;
        await using var cmd = Cmd(connection, sql, schemas);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Enums.Add(new EnumInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Labels = reader.GetString(2),
            });
        }
    }

    private static async Task ReadExtensionsAsync(NpgsqlConnection connection, DatabaseInventory inventory, CancellationToken cancellationToken)
    {
        const string sql = "SELECT extname, extversion FROM pg_catalog.pg_extension ORDER BY 1";
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            inventory.Extensions.Add(new ExtensionInfo { Name = reader.GetString(0), Version = reader.GetString(1) });
        }
    }

    private static string CharText(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return "";
        var value = reader.GetValue(ordinal)?.ToString() ?? "";
        return value == "\0" ? "" : value;
    }
}
