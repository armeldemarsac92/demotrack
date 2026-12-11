using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class DatedPositionFacts
{
    public static Task RefreshEditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        long revision, long previousRevision, CancellationToken token) => RefreshAsync(connection, transaction, token,
        "SELECT * FROM knowledge.dated_position_edition_people(@source, @revisions)",
        new { source, revisions = new[] { revision, previousRevision } });

    public static Task RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, string key, CancellationToken token) => RefreshAsync(connection, transaction, token,
        "SELECT * FROM knowledge.dated_position_withdrawal_people(@source, @scope, @key)", new { source, scope, key });

    public static Task RefreshPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        RefreshAsync(connection, transaction, token);

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
        string? peopleQuery = null, object? parameters = null)
    {
        Guid[] people = peopleQuery is null ? [] : (await connection.QueryAsync<Guid>(new CommandDefinition(
            peopleQuery, parameters, transaction, cancellationToken: token))).ToArray();
        if (people.Length == 0 && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT FROM knowledge.dated_position_recheck)", transaction: transaction, cancellationToken: token)))
            return;

        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + """

            SELECT knowledge.queue_dated_positions_for_people(@people) WHERE cardinality(@people) > 0;
            SELECT knowledge.reconcile_pending_dated_positions();
            """, new { people }, transaction, cancellationToken: token));
    }
}
