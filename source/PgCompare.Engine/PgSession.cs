using Npgsql;

namespace PgCompare.Engine;

public sealed class PgSession : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsSource;
    public NpgsqlConnection Connection { get; }
    public ServerIdentity Identity { get; }
    public ConnectionProfile Profile { get; }

    private PgSession(NpgsqlDataSource dataSource, bool ownsSource, NpgsqlConnection connection, ServerIdentity identity, ConnectionProfile profile)
    {
        _dataSource = dataSource;
        _ownsSource = ownsSource;
        Connection = connection;
        Identity = identity;
        Profile = profile;
    }

    public static async Task<PgSession> OpenAsync(ConnectionProfile profile, bool readOnly, CancellationToken cancellationToken)
    {
        var source = NpgsqlDataSource.Create(profile.ToBuilder().ConnectionString);
        try
        {
            return await OpenAsync(source, ownsSource: true, profile, readOnly, cancellationToken);
        }
        catch
        {
            await source.DisposeAsync();
            throw;
        }
    }

    public static async Task<PgSession> OpenAsync(NpgsqlDataSource dataSource, ConnectionProfile profile, bool readOnly, CancellationToken cancellationToken) =>
        await OpenAsync(dataSource, ownsSource: false, profile, readOnly, cancellationToken);

    private static async Task<PgSession> OpenAsync(NpgsqlDataSource dataSource, bool ownsSource, ConnectionProfile profile, bool readOnly, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await ConfigureAsync(connection, profile, readOnly, cancellationToken);
            var identity = await ServerIdentity.ProbeAsync(connection, profile, cancellationToken);
            VersionSupport.EnsureSupported(identity);
            return new PgSession(dataSource, ownsSource, connection, identity, profile);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task ConfigureAsync(NpgsqlConnection connection, ConnectionProfile profile, bool readOnly, CancellationToken cancellationToken)
    {
        await using (var settings = new NpgsqlCommand(
            """
            SELECT pg_catalog.set_config('statement_timeout', @statement_timeout, false),
                   pg_catalog.set_config('lock_timeout', @lock_timeout, false),
                   pg_catalog.set_config('TimeZone', 'UTC', false),
                   pg_catalog.set_config('extra_float_digits', '1', false),
                   pg_catalog.set_config('bytea_output', 'hex', false),
                   pg_catalog.set_config('search_path', 'pg_catalog', false),
                   pg_catalog.set_config('standard_conforming_strings', 'on', false)
            """, connection))
        {
            settings.Parameters.AddWithValue("statement_timeout", profile.StatementTimeoutMs.ToString());
            settings.Parameters.AddWithValue("lock_timeout", profile.LockTimeoutMs.ToString());
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }

        var begin = readOnly
            ? "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY"
            : "BEGIN ISOLATION LEVEL REPEATABLE READ READ WRITE";
        await using var tx = new NpgsqlCommand(begin, connection);
        await tx.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(sql, Connection) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var rollback = new NpgsqlCommand("ROLLBACK", Connection);
            await rollback.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
            // The connection may already be broken. Disposal still releases it.
        }
        await Connection.DisposeAsync();
        if (_ownsSource) await _dataSource.DisposeAsync();
    }
}
