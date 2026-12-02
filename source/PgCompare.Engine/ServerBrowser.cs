using Npgsql;

namespace PgCompare.Engine;

public sealed class ServerBrowseResult
{
    public string MaintenanceDatabase { get; init; } = "";
    public ServerIdentity Identity { get; init; } = new();
    public List<string> Databases { get; init; } = [];
    public bool TlsValidationEnabled { get; init; }
    public string Redacted { get; init; } = "";
}

public static class ServerBrowser
{
    public static async Task<ServerBrowseResult> BrowseAsync(ConnectionProfile profile, CancellationToken cancellationToken)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.Database)) candidates.Add(profile.Database.Trim());
        if (!candidates.Contains("postgres")) candidates.Add("postgres");
        if (!candidates.Contains("template1")) candidates.Add("template1");

        Exception? last = null;
        foreach (var database in candidates)
        {
            try
            {
                var probe = profile.WithDatabase(database);
                await using var session = await PgSession.OpenAsync(probe, readOnly: true, cancellationToken);
                var databases = await CatalogReader.ListDatabasesAsync(session.Connection, cancellationToken);
                return new ServerBrowseResult
                {
                    MaintenanceDatabase = database,
                    Identity = session.Identity,
                    Databases = databases,
                    TlsValidationEnabled = profile.TlsValidationEnabled,
                    Redacted = probe.Redacted,
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not NotSupportedException)
            {
                last = ex;
            }
        }
        throw new InvalidOperationException("Could not connect. " + (last is null ? "" : PgErrors.Describe(last)));
    }
}
