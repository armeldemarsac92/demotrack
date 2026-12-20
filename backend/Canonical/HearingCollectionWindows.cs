using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HearingCollectionWindows(NpgsqlDataSource dataSource)
{
    internal async Task<(DateOnly From, DateOnly To)?> PendingAsync(string source, bool archive, DateOnly earliest,
        CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var pending = await db.QuerySingleOrDefaultAsync<(DateTime From, DateTime To)?>(new CommandDefinition("""
            SELECT window_start::timestamp, window_end::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @source AND archive = @archive AND (archive OR automatic) AND NOT complete AND NOT split
              AND window_end >= @earliest AND (retry_after IS NULL OR retry_after <= statement_timestamp())
            ORDER BY window_start LIMIT 1
            """, new { source, archive, earliest = earliest.ToDateTime(TimeOnly.MinValue) }, cancellationToken: token));
        return pending is { } retry ? (DateOnly.FromDateTime(retry.From), DateOnly.FromDateTime(retry.To)) : null;
    }

    internal async Task<DateOnly?> LatestRecentAsync(string source, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var last = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
            SELECT max(window_end)::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @source AND automatic AND NOT archive
            """, new { source }, cancellationToken: token));
        return last is { } covered ? DateOnly.FromDateTime(covered) : null;
    }

    internal async Task<DateOnly?> EarliestRequestedAsync(CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var date = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
            SELECT min(after_on)::timestamp FROM knowledge.pending_parliamentary_affiliation
            """, cancellationToken: token));
        return date is { } requested ? DateOnly.FromDateTime(requested) : null;
    }

    internal async Task<(DateOnly From, DateOnly To)[]> ArchiveWindowsAsync(string source, DateOnly earliest,
        CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var windows = await db.QueryAsync<(DateTime From, DateTime To)>(new CommandDefinition("""
            SELECT window_start::timestamp, window_end::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @source AND archive AND window_end >= @earliest
            ORDER BY window_end DESC, window_start
            """, new { source, earliest = earliest.ToDateTime(TimeOnly.MinValue) }, cancellationToken: token));
        return windows.Select(window => (DateOnly.FromDateTime(window.From), DateOnly.FromDateTime(window.To))).ToArray();
    }

    internal async Task SaveAsync(string source, bool archive, bool automatic, (DateOnly From, DateOnly To) window, bool complete,
        CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var split = (archive || automatic) && !complete && window.From < window.To;
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hearing_collection_window (source, archive, window_start, window_end, complete, split, retry_after, automatic)
            VALUES (@source, @archive, @from, @to, @complete, @split,
                CASE WHEN (@archive OR @automatic) AND NOT @complete AND NOT @split THEN statement_timestamp() + interval '1 day' END, @automatic)
            ON CONFLICT (source, archive, window_start, window_end) DO UPDATE
            SET complete = EXCLUDED.complete, split = EXCLUDED.split, retry_after = EXCLUDED.retry_after,
                automatic = EXCLUDED.automatic OR ingestion.hearing_collection_window.automatic, checked_at = statement_timestamp()
            """, new { source, archive, automatic, from = window.From.ToDateTime(TimeOnly.MinValue), to = window.To.ToDateTime(TimeOnly.MinValue), complete, split }, tx, cancellationToken: token));
        if (split)
        {
            var middle = window.From.AddDays((window.To.DayNumber - window.From.DayNumber) / 2);
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.hearing_collection_window (source, archive, automatic, window_start, window_end, complete)
                VALUES (@source, @archive, @automatic, @from, @middle, false), (@source, @archive, @automatic, @next, @to, false)
                ON CONFLICT DO NOTHING
                """, new { source, archive, automatic, from = window.From.ToDateTime(TimeOnly.MinValue), middle = middle.ToDateTime(TimeOnly.MinValue), next = middle.AddDays(1).ToDateTime(TimeOnly.MinValue), to = window.To.ToDateTime(TimeOnly.MinValue) }, tx, cancellationToken: token));
        }
        await tx.CommitAsync(token);
    }

}
