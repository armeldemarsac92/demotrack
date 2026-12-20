using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// A concurrent commit may add a witness or a competing spelling while we wait.
// Re-read under lock and acquire the expanded set in order if necessary.
internal static class ProjectionLocks
{
    internal static async Task<T[]> AcquireAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Func<Task<T[]>> read, Func<T, long> block, CancellationToken token)
    {
        var affected = await read();
        const string point = "projection_dependencies";
        while (affected.Length != 0)
        {
            var blocks = affected.Select(block).ToHashSet();
            await transaction.SaveAsync(point, token);
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT pg_advisory_xact_lock(key)
                FROM unnest(@keys::bigint[]) AS ordered(key) ORDER BY key
                """, new { keys = blocks.ToArray() }, transaction, cancellationToken: token));

            affected = await read();
            if (affected.All(row => blocks.Contains(block(row))))
            {
                await transaction.ReleaseAsync(point, token);
                return affected;
            }

            await transaction.RollbackAsync(point, token);
            await transaction.ReleaseAsync(point, token);
        }

        return [];
    }
}
