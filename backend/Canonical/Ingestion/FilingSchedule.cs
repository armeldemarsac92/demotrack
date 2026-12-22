using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class FilingSchedule
{
    internal static async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(IServiceProvider services,
        string source, string[] keys, TimeSpan interval, DateTimeOffset now, CancellationToken token)
    {
        (int Count, DateTime? Oldest) confirmations;
        await using (var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token))
        {
            // A new selection must be collected if even one reference has never been confirmed.
            confirmations = await db.QuerySingleAsync<(int, DateTime?)>(new CommandDefinition("""
                SELECT count(*)::int, min(confirmed_at)
                FROM ingestion.filing_edition
                WHERE source = @source AND record_key = ANY(@keys) AND active
                """, new { source, keys }, cancellationToken: token));
        }
        if (confirmations.Count == keys.Length && confirmations.Oldest is { } confirmed && confirmed + interval > now.UtcDateTime)
            return (confirmed + interval - now.UtcDateTime, null);

        var result = await CanonicalHost.ImportAsync(services, source, token);
        return (interval, result?.Outcome ?? "unchanged");
    }
}
