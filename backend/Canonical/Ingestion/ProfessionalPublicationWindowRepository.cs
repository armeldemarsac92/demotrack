using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ProfessionalPublicationWindowRepository(NpgsqlConnection db, string source)
{
    internal sealed record Window(DateTime From, DateTime Through)
    {
        internal DateOnly First => DateOnly.FromDateTime(From);
        internal DateOnly Last => DateOnly.FromDateTime(Through);
    }

    internal Task<bool> TryLockAsync(CancellationToken token) => db.ExecuteScalarAsync<bool>(new CommandDefinition("""
        SELECT pg_try_advisory_lock(hashtextextended('professional-publication-window:' || @source, 0))
        """, new { source }, cancellationToken: token));

    internal Task UnlockAsync() => db.ExecuteAsync(new CommandDefinition("""
        SELECT pg_advisory_unlock(hashtextextended('professional-publication-window:' || @source, 0))
        """, new { source }));

    internal Task<bool> ProviderReadyAsync(CancellationToken token) => db.ExecuteScalarAsync<bool>(new CommandDefinition($"""
        SELECT {EnrichmentQueue.ProviderReady}
        """, new { Kind = source }, cancellationToken: token));

    internal Task<bool> RecentDueAsync(DateTime today, DateTimeOffset now, CancellationToken token) => db.ExecuteScalarAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (SELECT FROM generate_series(@today::date - 30, @today::date - 6, interval '1 day') day
            WHERE NOT EXISTS (SELECT FROM ingestion.professional_publication_window w
                WHERE w.source = @source AND w.complete AND w.checked_at > @now - interval '7 days'
                AND day::date BETWEEN w.starts_on AND w.ends_on)
              AND NOT EXISTS (SELECT FROM ingestion.professional_publication_window p
                WHERE p.source = @source AND NOT p.complete AND p.starts_on = day::date AND p.ends_on = day::date
                  AND p.attempts >= 2 AND p.checked_at > statement_timestamp() - interval '15 minutes'))
        """, new { source, today, now }, cancellationToken: token));

    internal Task<Window?> PendingAsync(CancellationToken token) => db.QuerySingleOrDefaultAsync<Window>(new CommandDefinition("""
        SELECT p.starts_on::timestamp AS "From", p.ends_on::timestamp AS "Through"
        FROM ingestion.professional_publication_window p
        WHERE p.source = @source AND NOT p.complete AND p.split_at IS NULL
          AND (p.starts_on <> p.ends_on OR p.attempts < 2 OR p.checked_at <= statement_timestamp() - interval '15 minutes')
          AND EXISTS (SELECT FROM generate_series(p.starts_on, p.ends_on, interval '1 day') day
              WHERE NOT EXISTS (SELECT FROM ingestion.professional_publication_window w
                  WHERE w.source = p.source AND w.complete AND day::date BETWEEN w.starts_on AND w.ends_on
                    AND w.checked_at >= p.checked_at))
        ORDER BY p.checked_at, p.starts_on DESC LIMIT 1
        """, new { source }, cancellationToken: token));

    internal Task<bool> DeferredAsync(CancellationToken token) => db.ExecuteScalarAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (SELECT FROM ingestion.professional_publication_window p
            WHERE p.source = @source AND NOT p.complete AND p.starts_on = p.ends_on AND p.attempts >= 2
              AND NOT EXISTS (SELECT FROM ingestion.professional_publication_window w
                  WHERE w.source = p.source AND w.complete AND p.starts_on BETWEEN w.starts_on AND w.ends_on
                    AND w.checked_at >= p.checked_at))
        """, new { source }, cancellationToken: token));

    internal Task<DateTime?> ArchiveCutoffAsync(CancellationToken token) => db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
        SELECT min(lead.after_on)::timestamp FROM knowledge.professional_publication_lead lead
        WHERE NOT EXISTS (SELECT FROM knowledge.professional_publication_stock evidence WHERE evidence.request_key = lead.request_key)
        """, cancellationToken: token));

    internal Task<Window?> MissingAsync(DateOnly first, DateOnly through, DateTimeOffset? checkedSince,
        CancellationToken token) => db.QuerySingleOrDefaultAsync<Window>(new CommandDefinition("""
        WITH uncovered AS (
            SELECT day::date AS day FROM generate_series(@first::date, @through::date, interval '1 day') day
            WHERE NOT EXISTS (SELECT FROM ingestion.professional_publication_window w
                WHERE w.source = @source AND w.complete AND day::date BETWEEN w.starts_on AND w.ends_on
                  AND (@checkedSince::timestamptz IS NULL OR w.checked_at > @checkedSince))
              AND NOT EXISTS (SELECT FROM ingestion.professional_publication_window p
                WHERE p.source = @source AND NOT p.complete AND p.starts_on = day::date AND p.ends_on = day::date
                  AND p.attempts >= 2 AND p.checked_at > statement_timestamp() - interval '15 minutes')
        ), contiguous AS (
            SELECT day, day - row_number() OVER (ORDER BY day)::integer AS group_day FROM uncovered
        )
        SELECT greatest(min(day), max(day) - 30)::timestamp AS "From", max(day)::timestamp AS "Through"
        FROM contiguous GROUP BY group_day ORDER BY max(day) DESC LIMIT 1
        """, new { source, first = first.ToDateTime(TimeOnly.MinValue), through = through.ToDateTime(TimeOnly.MinValue), checkedSince }, cancellationToken: token));

    internal Task BeginAsync(DateOnly from, DateOnly through, CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
        INSERT INTO ingestion.professional_publication_window(source, starts_on, ends_on, complete, attempts)
        VALUES (@source,@starts,@ends,false,1) ON CONFLICT (source,starts_on,ends_on) DO UPDATE SET
            attempts = CASE WHEN professional_publication_window.complete THEN 1 ELSE professional_publication_window.attempts + 1 END,
            complete = false, split_at = NULL, checked_at = statement_timestamp()
        """, Args(from, through), cancellationToken: token));

    internal Task CompleteAsync(DateOnly from, DateOnly through, CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
        UPDATE ingestion.professional_publication_window SET complete = true, attempts = 0, checked_at = statement_timestamp()
        WHERE (source,starts_on,ends_on) = (@source,@starts,@ends)
        """, Args(from, through), cancellationToken: token));

    internal Task SplitAsync(DateOnly from, DateOnly through, CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
        WITH split AS (
            UPDATE ingestion.professional_publication_window SET split_at = statement_timestamp()
            WHERE (source,starts_on,ends_on) = (@source,@starts,@ends) AND attempts >= 2 AND NOT complete AND starts_on < ends_on
            RETURNING starts_on, ends_on, starts_on + (ends_on - starts_on) / 2 AS middle
        )
        INSERT INTO ingestion.professional_publication_window(source,starts_on,ends_on,complete)
        SELECT @source, s.starts_on, s.middle, false FROM split s
        UNION ALL SELECT @source,s.middle + 1,s.ends_on,false FROM split s
        ON CONFLICT DO NOTHING
        """, Args(from, through), cancellationToken: token));

    internal Task RateLimitedAsync(DateOnly from, DateOnly through, DateTimeOffset blockedUntil, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition($"""
            WITH {EnrichmentQueue.Cooldown}
            UPDATE ingestion.professional_publication_window SET attempts = greatest(attempts - 1, 0)
            WHERE (source,starts_on,ends_on) = (@Kind,@starts,@ends)
            """, new { Kind = source, BlockedUntil = blockedUntil, starts = from.ToDateTime(TimeOnly.MinValue), ends = through.ToDateTime(TimeOnly.MinValue) }, cancellationToken: token));

    private object Args(DateOnly from, DateOnly through) => new
    {
        source,
        starts = from.ToDateTime(TimeOnly.MinValue),
        ends = through.ToDateTime(TimeOnly.MinValue)
    };
}
