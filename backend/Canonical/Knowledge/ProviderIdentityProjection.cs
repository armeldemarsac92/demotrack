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
}
