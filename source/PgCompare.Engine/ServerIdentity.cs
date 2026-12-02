using Npgsql;

namespace PgCompare.Engine;

public enum SameDatabaseDecision
{
    Distinct,
    Same,
    Unknown,
}

public sealed record ServerIdentity
{
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Database { get; init; } = "";
    public long DatabaseOid { get; init; }
    public string UserName { get; init; } = "";
    public string SessionUser { get; init; } = "";
    public string Version { get; init; } = "";
    public int VersionNum { get; init; }
    public int MajorVersion { get; init; }
    public string Encoding { get; init; } = "";
    public string? ServerAddress { get; init; }
    public int? ServerPort { get; init; }
    public bool InRecovery { get; init; }
    public bool IsSuperuser { get; init; }
    public bool BypassRls { get; init; }
    public long? SystemIdentifier { get; init; }
    public int BackendPid { get; init; }

    public string Display =>
        $"{UserName} @ {Host}:{Port}/{Database} · PostgreSQL {Version} · {Encoding}" +
        (SystemIdentifier is long id ? $" · system {id}" : " · system identifier unavailable");

    public static async Task<ServerIdentity> ProbeAsync(NpgsqlConnection connection, ConnectionProfile profile, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT current_database(),
                   current_user,
                   session_user,
                   current_setting('server_version'),
                   current_setting('server_version_num')::int,
                   current_setting('server_encoding'),
                   inet_server_addr()::text,
                   inet_server_port(),
                   pg_is_in_recovery(),
                   (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database()),
                   current_setting('is_superuser') = 'on',
                   pg_catalog.pg_backend_pid(),
                   (SELECT rolbypassrls FROM pg_catalog.pg_roles WHERE rolname = current_user)
            """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The server did not return a connection identity.");

        var versionNum = reader.GetInt32(4);
        var identity = new ServerIdentity
        {
            Host = profile.Host.Trim(),
            Port = profile.Port,
            Database = reader.GetString(0),
            DatabaseOid = Convert.ToInt64(reader.GetValue(9)),
            UserName = reader.GetString(1),
            SessionUser = reader.GetString(2),
            Version = reader.GetString(3),
            VersionNum = versionNum,
            MajorVersion = versionNum / 10000,
            Encoding = reader.GetString(5),
            ServerAddress = reader.IsDBNull(6) ? null : reader.GetString(6),
            ServerPort = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7)),
            InRecovery = reader.GetBoolean(8),
            IsSuperuser = reader.GetBoolean(10),
            BackendPid = reader.GetInt32(11),
            BypassRls = !reader.IsDBNull(12) && reader.GetBoolean(12),
        };
        await reader.DisposeAsync();

        long? systemId = null;
        // The session runs inside one transaction and a failed statement aborts it. A savepoint lets a role that may not
        // call pg_control_system() still connect; repair is then blocked, as intended, instead of every query failing.
        await using (var save = new NpgsqlCommand("SAVEPOINT pgcmp_probe", connection))
            await save.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            var raw = await new NpgsqlCommand("SELECT system_identifier FROM pg_catalog.pg_control_system()", connection)
                .ExecuteScalarAsync(cancellationToken);
            if (raw is not null and not DBNull) systemId = Convert.ToInt64(raw);
            await using var release = new NpgsqlCommand("RELEASE SAVEPOINT pgcmp_probe", connection);
            await release.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException)
        {
            systemId = null;
            await using var back = new NpgsqlCommand("ROLLBACK TO SAVEPOINT pgcmp_probe", connection);
            await back.ExecuteNonQueryAsync(cancellationToken);
        }

        return identity with { SystemIdentifier = systemId };
    }
}

public static class SameDatabase
{
    public static SameDatabaseDecision Decide(ServerIdentity source, ServerIdentity destination)
    {
        if (source.SystemIdentifier is null || destination.SystemIdentifier is null)
            return SameDatabaseDecision.Unknown;
        if (source.SystemIdentifier == destination.SystemIdentifier && source.DatabaseOid == destination.DatabaseOid)
            return SameDatabaseDecision.Same;
        return SameDatabaseDecision.Distinct;
    }

    public static void EnsureRepairAllowed(ServerIdentity source, ServerIdentity destination)
    {
        switch (Decide(source, destination))
        {
            case SameDatabaseDecision.Same:
                throw new InvalidOperationException(
                    "Repair blocked: source and destination resolve to the same database on the same PostgreSQL system. The source is never modified, and writing here would change the reference.");
            case SameDatabaseDecision.Unknown:
                throw new InvalidOperationException(
                    "Repair blocked: PG Compare could not read pg_control_system().system_identifier on both servers, so it cannot prove these are different databases.");
        }
    }
}

public static class VersionSupport
{
    public const int MinMajor = 14;
    public const int MaxMajor = 18;

    public static string Describe() =>
        $"PostgreSQL {MinMajor} through {MaxMajor}. PostgreSQL 19 is not supported in this release (not generally available as of 24 October 2026).";

    public static void EnsureSupported(ServerIdentity identity)
    {
        if (identity.MajorVersion < MinMajor || identity.MajorVersion > MaxMajor)
        {
            throw new NotSupportedException(
                $"PostgreSQL {identity.MajorVersion} is outside the supported range ({MinMajor}–{MaxMajor}). " +
                "PG Compare will not query an untested catalog and report it as a match. " + Describe());
        }
    }
}
