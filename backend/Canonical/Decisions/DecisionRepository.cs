using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class DecisionRepository
{
    internal sealed record CoverageWindow(string DocumentId, string CoverageStart, string CoverageEnd, string Filename);

    internal static Task<IEnumerable<DecisionItem>> ProfileAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] members, CancellationToken token) =>
        connection.QueryAsync<DecisionItem>(new CommandDefinition(DecisionQueries.Profile, new { members }, transaction,
            commandTimeout: 2, cancellationToken: token));

    internal static Task<List<DecisionItem>> PageAsync(NpgsqlDataSource dataSource, Guid id, long after, int limit,
        CancellationToken token) =>
        ReadAsync<DecisionItem>(dataSource, DecisionQueries.Page, new { id, after, limit }, token);

    internal static Task<List<CoverageWindow>> CoverageAsync(NpgsqlDataSource dataSource, CancellationToken token) =>
        ReadAsync<CoverageWindow>(dataSource, DecisionQueries.Coverage, null, token);

    private static async Task<List<T>> ReadAsync<T>(NpgsqlDataSource dataSource, string sql, object? parameters,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var rows = await connection.QueryAsync<T>(new CommandDefinition("SET LOCAL jit = off;\n" + sql, parameters,
            transaction, commandTimeout: 2, cancellationToken: token));
        await transaction.CommitAsync(token);
        return rows.AsList();
    }
}
