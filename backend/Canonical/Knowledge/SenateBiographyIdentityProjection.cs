using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class SenateBiographyIdentityProjection
{
    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token)
    {
        if (source is not (SenatConnector.Source or HistoricalManualSources.Biographies))
            return;

        // A separate statement sees both the caller's new projection and the other source's last committed projection.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('demotrack.senate_biography_identity_link', 0))",
            transaction: transaction, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.refresh_senate_biography_identity_links()",
            transaction: transaction, cancellationToken: token));
    }
}
