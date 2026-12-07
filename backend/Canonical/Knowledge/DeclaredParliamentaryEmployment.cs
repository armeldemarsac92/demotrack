using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class DeclaredParliamentaryEmployment
{
    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token)
    {
        if (source is not (HatvpConnector.Source or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source))
        {
            return;
        }

        await connection.ExecuteAsync(new CommandDefinition("SELECT read_model.refresh_declared_parliamentary_employment()",
            transaction: transaction, cancellationToken: token));
    }
}
