using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class FilingSchedule
{
    internal static async Task<(TimeSpan Delay, SnapshotResult? Result)> CollectAsync(IServiceProvider services,
        string source, IFilingReader reader, TimeSpan interval, DateTimeOffset? scheduledAt, CancellationToken token)
    {
        var clock = services.GetRequiredService<TimeProvider>();
        var keys = reader.SelectedKeys.ToArray();
        if (keys.Length == 0 || keys.Any(string.IsNullOrWhiteSpace) || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new InvalidDataException("La sélection doit contenir des références de dépôts distinctes.");

        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        var provider = SourceCatalog.Find(source)?.PublicationApi?.Key ?? source;
        await using var collection = new ProviderCollection(db, provider);
        if (!await collection.TryLockAsync(token))
            throw new InvalidOperationException("Une collecte de ces dépôts est déjà en cours.");
        await collection.CheckAsync(clock.GetUtcNow(), token);

        var schedule = await db.QueryAsync<Reference>(new CommandDefinition("""
            SELECT k.key, f.confirmed_at AS ConfirmedAt, p.record_key IS NOT NULL AS Pending
            FROM unnest(@keys::text[]) WITH ORDINALITY AS k(key, ordinal)
            LEFT JOIN ingestion.filing_edition f ON f.source = @source AND f.record_key = k.key
                AND (f.active OR f.notice_disputed OR f.notice_copy)
            LEFT JOIN ingestion.pending_filing p ON p.source = @source AND p.record_key = k.key
            ORDER BY k.ordinal
            """, new { source, keys }, cancellationToken: token));

        // A new explicit import refreshes the selected keys. After a failure
        // both entry points resume remaining work and newly due references.
        var refresh = scheduledAt is null && !schedule.Any(item => item.Pending);
        var now = (scheduledAt ?? clock.GetUtcNow()).UtcDateTime;
        var due = new List<string>();
        var delay = interval;
        foreach (var item in schedule)
        {
            if (refresh || item.Pending || item.ConfirmedAt is not { } last || last + interval <= now)
                due.Add(item.Key);
            else if (last + interval - now < delay)
                delay = last + interval - now;
        }
        if (due.Count == 0)
            return (delay, null);

        // Reserve before the first HTTP request. Each admission removes its
        // own reservation in the transaction recording that chain.
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.pending_filing (source, record_key)
            SELECT @source, unnest(@keys::text[])
            ON CONFLICT DO NOTHING
            """, new { source, keys = due.ToArray() }, cancellationToken: token));
        try
        {
            var result = await HistoricalFilings.CollectAsync(db, source, due, key => reader.ReadAsync(key, token), token);
            return (delay, result);
        }
        catch (PublicationRateLimitedException error)
        {
            await collection.DeferAsync(error.BlockedUntil, error.StatusCode);
            throw;
        }
    }

    private sealed record Reference(string Key, DateTime? ConfirmedAt, bool Pending);
}
