using System.Data;
using System.Net;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// A CLI and a worker can share a provider. Their PostgreSQL session lock
// spans requests, but each accepted capture commits its own transaction.
internal sealed class ProviderCollection(NpgsqlConnection connection, string source) : IAsyncDisposable
{
    private bool acquired;

    internal async Task<bool> TryLockAsync(CancellationToken token)
    {
        acquired = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(hashtextextended(@source, 0))", new { source }, cancellationToken: token));
        return acquired;
    }

    internal async Task CheckAsync(DateTimeOffset now, CancellationToken token)
    {
        if (await PendingAsync(now, token) is { } blocked)
            throw new PublicationRateLimitedException(blocked.Until, (HttpStatusCode?)blocked.Status ?? HttpStatusCode.TooManyRequests);
    }

    internal Task<Block?> PendingAsync(DateTimeOffset now, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<Block>(new CommandDefinition("""
            SELECT blocked_until AS "Until", http_status AS "Status"
            FROM knowledge.enrichment_provider_cooldown WHERE provider = @source AND blocked_until > @now
            """, new { source, now = now.UtcDateTime }, cancellationToken: token));

    // The remote restriction outlives the calling command, including an
    // interrupted import. Keep the status that goes with the latest deadline.
    internal Task DeferAsync(DateTimeOffset until, HttpStatusCode? status) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.enrichment_provider_cooldown AS provider (provider, blocked_until, http_status)
            VALUES (@source, @until, @status)
            ON CONFLICT (provider) DO UPDATE
            SET blocked_until = EXCLUDED.blocked_until, http_status = EXCLUDED.http_status
            WHERE provider.blocked_until < EXCLUDED.blocked_until
            """, new { source, until = until.UtcDateTime, status = (int?)status }));

    public async ValueTask DisposeAsync()
    {
        if (acquired && connection.State == ConnectionState.Open)
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_unlock(hashtextextended(@source, 0))", new { source }));
    }

    internal sealed record Block(DateTime Until, int? Status);
}
