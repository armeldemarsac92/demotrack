using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class CabinetPositionCorroboration
{
    public static bool HandlesSource(string source) =>
        source is HatvpMobilityOpinionObservations.Source or EthicsConnector.Source or JorfConnector.Source;

    public static Task RefreshSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string? scope, CancellationToken token) => HandlesSource(source)
        ? RefreshAsync(connection, transaction, source == HatvpMobilityOpinionObservations.Source && scope?.Length > 0 ? scope : null, token)
        : RefreshPendingAsync(connection, transaction, token);

    public static async Task RefreshPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var pending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT FROM knowledge.cabinet_position_corroboration_recheck)",
            transaction: transaction, cancellationToken: token));
        if (pending)
            await RefreshAsync(connection, transaction, null, token, pendingOnly: true);
    }

    public static Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string? scope, CancellationToken token, bool pendingOnly = false) => connection.ExecuteAsync(new CommandDefinition(
        IdentityResolution.Lock + "SELECT knowledge.refresh_cabinet_position_corroboration(@scope::text, @pendingOnly);",
        new { scope, pendingOnly }, transaction, cancellationToken: token));
}
