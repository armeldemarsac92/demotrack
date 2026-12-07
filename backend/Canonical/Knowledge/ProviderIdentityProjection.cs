using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ProviderIdentityProjection
{
    public static Task RefreshHatvpParliamentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token) => source is AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source
            or HatvpConnector.Source or CanonicalHatvpParliamentIdentity.Source
        ? connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.refresh_hatvp_parliament_identity_links()",
            transaction: transaction, cancellationToken: token))
        : Task.CompletedTask;

    public static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token)
    {
        if (source is not (AssembleeConnector.Source or AssembleeConnector.ArchiveSource))
        {
            return;
        }

        // The source snapshot is already written. Serialize link refreshes without locking the other source row.
        // The refresh runs as a separate read-committed statement, seeing its own snapshot and the other committed one.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('demotrack.assemblee_identity_link', 0))",
            transaction: transaction, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.refresh_assemblee_identity_links()",
            transaction: transaction, cancellationToken: token));
    }
}
