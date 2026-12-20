using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class DecisionRepository
{
    internal sealed record Coverage(List<CoverageWindow> Items, List<DailyIssue> DailyIssues);
    internal sealed record DailyIssue(string Filename, string Outcome);
    internal sealed record CoverageWindow(string DocumentId, string CoverageStart, string CoverageEnd, string Filename);

    internal static async Task<IEnumerable<DecisionItem>> ProfileAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] members, CancellationToken token)
    {
        var rows = await connection.QueryAsync<DecisionItem>(new CommandDefinition(DecisionQueries.Profile, new { members }, transaction,
            commandTimeout: 2, cancellationToken: token));
        return await ActTimingRepository.AttachAsync(connection, transaction, rows.AsList(), token);
    }

    internal static async Task<List<DecisionItem>> PageAsync(NpgsqlDataSource dataSource, Guid id, long after, int limit,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var rows = await connection.QueryAsync<DecisionItem>(new CommandDefinition("SET LOCAL jit = off;\n" + DecisionQueries.Page,
            new { id, after, limit }, transaction, commandTimeout: 2, cancellationToken: token));
        var result = await ActTimingRepository.AttachAsync(connection, transaction, rows.AsList(), token);
        await transaction.CommitAsync(token);
        return result;
    }

    internal static async Task<Coverage> CoverageAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        using var rows = await connection.QueryMultipleAsync(new CommandDefinition("SET LOCAL jit = off;\n" + DecisionQueries.Coverage,
            new { JorfStock.MappingRevision }, transaction, commandTimeout: 2, cancellationToken: token));
        var result = new Coverage((await rows.ReadAsync<CoverageWindow>()).AsList(), (await rows.ReadAsync<DailyIssue>()).AsList());
        await transaction.CommitAsync(token);
        return result;
    }
}
