using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// A concurrent commit may add a witness or a competing spelling while we wait.
// Re-read under lock and acquire the expanded set in order if necessary.
internal static class ProjectionLocks
{
    // Large rosters can touch tens of thousands of keys in one transaction.
    // PostgreSQL locks the existing row even when the update condition is false.
    internal static Task LockRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long[] keys,
        CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.projection_block_lock(key)
            SELECT key FROM unnest(@keys) key ORDER BY key
            ON CONFLICT (key) DO UPDATE SET key = excluded.key WHERE false
            """, new { keys }, transaction, cancellationToken: token));

    internal static async Task<T[]> AcquireAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Func<Task<T[]>> read, Func<T, long> block, CancellationToken token, bool useRowLocks = false)
    {
        var affected = await read();
        const string point = "projection_dependencies";
        while (affected.Length != 0)
        {
            var blocks = affected.Select(block).ToHashSet();
            await transaction.SaveAsync(point, token);
            if (useRowLocks)
                await LockRowsAsync(connection, transaction, blocks.ToArray(), token);
            else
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
