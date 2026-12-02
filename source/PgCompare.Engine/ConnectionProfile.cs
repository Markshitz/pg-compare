using Npgsql;

namespace PgCompare.Engine;

public enum SslModePreference
{
    VerifyFull = 0,
    VerifyCA = 1,
    Require = 2,
    Prefer = 3,
    Disable = 4,
}

public sealed class ConnectionProfile
{
    public string Name { get; init; } = "connection";
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 5432;
    public string Database { get; init; } = "postgres";
    public string Username { get; init; } = "postgres";
    public string? Password { get; init; }
    public SslModePreference SslMode { get; init; } = SslModePreference.VerifyFull;
    public int ConnectTimeoutSeconds { get; init; } = 15;
    public int StatementTimeoutMs { get; init; }
    public int LockTimeoutMs { get; init; }
    public string ApplicationName { get; init; } = "PG Compare";

    public bool TlsValidationEnabled =>
        SslMode is SslModePreference.VerifyFull or SslModePreference.VerifyCA;

    public string Redacted =>
        $"{Username}@{Host}:{Port}/{Database} ssl={SslMode}";

    public ConnectionProfile WithDatabase(string database) => new()
    {
        Name = Name,
        Host = Host,
        Port = Port,
        Database = database,
        Username = Username,
        Password = Password,
        SslMode = SslMode,
        ConnectTimeoutSeconds = ConnectTimeoutSeconds,
        StatementTimeoutMs = StatementTimeoutMs,
        LockTimeoutMs = LockTimeoutMs,
        ApplicationName = ApplicationName,
    };

    public NpgsqlConnectionStringBuilder ToBuilder()
    {
        if (string.IsNullOrWhiteSpace(Host)) throw new ArgumentException("Host is required.");
        if (Port is < 1 or > 65535) throw new ArgumentException("Port is out of range.");
        if (string.IsNullOrWhiteSpace(Database)) throw new ArgumentException("Database is required.");
        if (string.IsNullOrWhiteSpace(Username)) throw new ArgumentException("Username is required.");
        if (ConnectTimeoutSeconds < 1) throw new ArgumentException("Connect timeout must be at least 1 second.");
        if (StatementTimeoutMs < 0 || LockTimeoutMs < 0) throw new ArgumentException("Timeouts cannot be negative.");
        RejectBreakout(Host, "Host");
        RejectBreakout(Database, "Database");
        RejectBreakout(Username, "Username");

        var ssl = SslMode;
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host.Trim(),
            Port = Port,
            Database = Database.Trim(),
            Username = Username.Trim(),
            Password = Password ?? "",
            Timeout = ConnectTimeoutSeconds,
            CommandTimeout = 0,
            ApplicationName = string.IsNullOrWhiteSpace(ApplicationName) ? "PG Compare" : ApplicationName.Trim(),
            Pooling = true,
            MaxPoolSize = 8,
            IncludeErrorDetail = false,
        };
        builder.SslMode = ssl switch
        {
            SslModePreference.Disable => Npgsql.SslMode.Disable,
            SslModePreference.Prefer => Npgsql.SslMode.Prefer,
            SslModePreference.Require => Npgsql.SslMode.Require,
            SslModePreference.VerifyCA => Npgsql.SslMode.VerifyCA,
            _ => Npgsql.SslMode.VerifyFull,
        };
        return builder;
    }

    private static void RejectBreakout(string value, string name)
    {
        if (value.IndexOfAny([';', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException(name + " contains a character that is not allowed.");
    }
}

public static class PgErrors
{
    public static string Describe(Exception exception)
    {
        if (exception is OperationCanceledException) return "Cancelled.";
        if (exception is PostgresException pg)
            return $"PostgreSQL {pg.SqlState}: {pg.MessageText}";
        if (exception is NpgsqlException npg && npg.InnerException is not null)
            return npg.Message + " (" + npg.InnerException.Message + ")";
        return exception.Message;
    }
}
