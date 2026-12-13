using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record CollectionSchedule(string Source, string Selector, string Provider, TimeSpan? Interval);

internal sealed record CollectionLease(string Source, string Selector, string Provider, Guid Token, int Attempts,
    DateOnly? ArchiveEnd, DateOnly? RecentThrough, DateOnly? RecentStart, bool NeedsArchiveLead);

internal sealed class CollectionLeaseLostException() : Exception("Le bail de collecte a expiré ou a changé.");

internal sealed record CollectionCompletion(string Outcome, long? Revision, TimeSpan? RetryDelay, TimeSpan? ProviderRetryAfter,
    DateOnly? NextArchiveEnd = null, DateOnly? NextRecentThrough = null, string? DeferredArchiveSelector = null,
    bool DeferredRecent = false);

internal sealed record CollectionScheduleStatus(string Source, string Selector, string Provider, TimeSpan? Interval,
    DateTime? NextDueAt, DateTime? LeaseExpiresAt, DateTime? ProviderBlockedUntil, DateTime? ProviderLeaseExpiresAt,
    int Attempts, string? LastOutcome, long? LastRevision, DateTime? LastStartedAt, DateTime? LastFinishedAt,
    DateTime? LastSucceededAt, long? SourceAcceptedRevision, long? SourceProjectedRevision, DateOnly? ArchiveEnd,
    DateOnly? RecentThrough);

internal sealed record CollectionProjectionBacklog(long PendingProjections, long ActivePendingProjections);

internal sealed class CollectionScheduleStore(NpgsqlDataSource dataSource)
{
    private const string ProjectionConsumer = "canonical_identity";
    private const string ActivePublication = "outbox.status IN ('pending', 'published') AND outbox.projection_failed_at IS NULL";
    private const string UnacknowledgedProjections = """
        FROM events.outbox AS outbox
        JOIN events.event_journal AS journal USING (event_id)
        WHERE journal.event_type = @EventType AND NOT EXISTS (
            SELECT FROM events.consumer_receipts AS receipt
            WHERE receipt.event_id = journal.event_id AND receipt.consumer_name = @Consumer)
        """;

    public async Task SeedAsync(IReadOnlyCollection<CollectionSchedule> schedules, CancellationToken cancellationToken)
    {
        if (schedules.Count == 0)
            return;

        var configured = schedules.ToArray();
        var keys = ScheduleKeys(configured);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.collection_provider (provider)
            SELECT DISTINCT provider FROM unnest(@Providers::text[]) AS configured(provider)
            ORDER BY provider
            ON CONFLICT DO NOTHING;

            INSERT INTO ingestion.collection_schedule AS schedule (source, selector, provider, cadence, archive_end, recent_start)
            SELECT source, selector, provider, NULLIF(interval_seconds, 0) * interval '1 second',
                   CASE WHEN selector = @ArchiveSelector THEN (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date END,
                   CASE WHEN selector = 'auto' AND window_days > 0
                        THEN (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date - window_days + 1 END
            FROM unnest(@Sources::text[], @Selectors::text[], @Providers::text[], @Intervals::double precision[], @WindowDays::int[])
                AS configured(source, selector, provider, interval_seconds, window_days)
            ORDER BY source, selector
            ON CONFLICT (source, selector) DO UPDATE
            SET provider = EXCLUDED.provider, cadence = EXCLUDED.cadence,
                recent_start = COALESCE(schedule.recent_start, EXCLUDED.recent_start),
                next_due_at = CASE WHEN schedule.next_due_at IS NULL AND EXCLUDED.cadence IS NOT NULL
                    THEN statement_timestamp() ELSE schedule.next_due_at END,
                attempts = CASE WHEN schedule.next_due_at IS NULL AND EXCLUDED.cadence IS NOT NULL
                    THEN 0 ELSE schedule.attempts END
            WHERE (schedule.provider, schedule.cadence) IS DISTINCT FROM (EXCLUDED.provider, EXCLUDED.cadence)
                OR (schedule.recent_start IS NULL AND EXCLUDED.recent_start IS NOT NULL)
            """, new
        {
            keys.Sources, keys.Selectors, keys.Providers,
            Intervals = configured.Select(schedule => schedule.Interval?.TotalSeconds ?? 0).ToArray(),
            WindowDays = configured.Select(schedule => ArchivedPublicationWindow.DaysFor(schedule.Source)).ToArray(),
            ArchiveSelector = ArchivedPublicationWindow.ScheduleSelector
        }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<CollectionLease?> ClaimAsync(IReadOnlyCollection<CollectionSchedule> schedules,
        TimeSpan leaseDuration, int maxPendingProjections, CancellationToken cancellationToken)
    {
        if (schedules.Count == 0)
            return null;

        var keys = ScheduleKeys(schedules);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Lock the provider first. Its lease row serializes claims across different schedules.
        return await connection.QuerySingleOrDefaultAsync<CollectionLease>(new CommandDefinition($"""
            WITH configured AS MATERIALIZED (
                SELECT * FROM unnest(@Sources::text[], @Selectors::text[], @Providers::text[])
                    AS enabled(source, selector, provider)
            ), candidate AS MATERIALIZED (
                SELECT schedule.source, schedule.selector, schedule.provider,
                       starts_with(schedule.selector, @ArchiveRetryPrefix) AND NOT (
                           schedule.retry_for_recent AND EXISTS (
                               SELECT FROM configured WHERE (source, selector, provider) = (schedule.source, 'auto', schedule.provider)
                           )
                       ) AS needs_archive_lead
                FROM ingestion.collection_schedule AS schedule
                JOIN ingestion.collection_provider AS provider ON provider.provider = schedule.provider
                WHERE schedule.next_due_at <= statement_timestamp()
                  AND EXISTS (
                      SELECT FROM configured
                      WHERE (configured.source, configured.provider) = (schedule.source, schedule.provider)
                        AND (configured.selector = schedule.selector OR (starts_with(schedule.selector, @ArchiveRetryPrefix)
                             AND (configured.selector = @ArchiveSelector OR (configured.selector = 'auto' AND schedule.retry_for_recent))))
                  )
                  AND (schedule.lease_expires_at IS NULL OR schedule.lease_expires_at <= statement_timestamp())
                  AND (provider.lease_expires_at IS NULL OR provider.lease_expires_at <= statement_timestamp())
                  AND (provider.blocked_until IS NULL OR provider.blocked_until <= statement_timestamp())
                  AND (
                      SELECT count(*) FROM (
                          SELECT 1
                          {UnacknowledgedProjections}
                          AND {ActivePublication}
                          LIMIT @MaxPendingProjections
                      ) AS pending
                  ) < @MaxPendingProjections
                ORDER BY schedule.next_due_at, schedule.source, schedule.selector
                LIMIT 1
                FOR NO KEY UPDATE OF provider SKIP LOCKED
            ), locked AS MATERIALIZED (
                SELECT schedule.source, schedule.selector, clock_timestamp() AS started_at, candidate.needs_archive_lead
                FROM ingestion.collection_schedule AS schedule
                JOIN candidate USING (source, selector, provider)
                WHERE schedule.next_due_at <= statement_timestamp()
                  AND (schedule.lease_expires_at IS NULL OR schedule.lease_expires_at <= statement_timestamp())
                FOR UPDATE OF schedule SKIP LOCKED
            ), claimed AS (
                UPDATE ingestion.collection_schedule AS schedule
                SET lease_token = @Token,
                    lease_expires_at = locked.started_at + @LeaseSeconds * interval '1 second',
                    attempts = schedule.attempts + 1,
                    last_started_at = locked.started_at
                FROM locked
                WHERE (schedule.source, schedule.selector) = (locked.source, locked.selector)
                RETURNING schedule.source, schedule.selector, schedule.provider, schedule.lease_token,
                          schedule.lease_expires_at, schedule.attempts, schedule.archive_end, schedule.recent_through,
                          schedule.recent_start, locked.needs_archive_lead
            ), occupied AS (
                UPDATE ingestion.collection_provider AS provider
                SET lease_token = claimed.lease_token, lease_expires_at = claimed.lease_expires_at
                FROM claimed WHERE provider.provider = claimed.provider
            )
            SELECT source AS "Source", selector AS "Selector", provider AS "Provider", lease_token AS "Token",
                attempts AS "Attempts", archive_end AS "ArchiveEnd", recent_through AS "RecentThrough",
                recent_start AS "RecentStart", needs_archive_lead AS "NeedsArchiveLead"
            FROM claimed
            """, new
        {
            keys.Sources, keys.Selectors, keys.Providers, MaxPendingProjections = maxPendingProjections,
            Token = Guid.NewGuid(), LeaseSeconds = leaseDuration.TotalSeconds,
            ArchiveSelector = ArchivedPublicationWindow.ScheduleSelector, ArchiveRetryPrefix = ArchivedPublicationWindow.RetryPrefix,
            ObservationBatchAccepted.EventType, Consumer = ProjectionConsumer
        }, cancellationToken: cancellationToken));
    }

    public async Task<bool> CompleteAsync(CollectionLease lease, CollectionCompletion completion,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH provider_claim AS MATERIALIZED (
                SELECT provider, lease_expires_at FROM ingestion.collection_provider
                WHERE provider = @Provider AND lease_token = @Token
                FOR NO KEY UPDATE
            ), schedule_claim AS MATERIALIZED (
                SELECT schedule.source, schedule.selector, provider_claim.lease_expires_at AS provider_expires_at
                FROM ingestion.collection_schedule AS schedule CROSS JOIN provider_claim
                WHERE schedule.source = @Source AND schedule.selector = @Selector
                  AND schedule.provider = provider_claim.provider AND schedule.lease_token = @Token
                FOR UPDATE OF schedule
            ), finishing AS MATERIALIZED (
                SELECT source, selector, provider_expires_at, clock_timestamp() AS finished_at FROM schedule_claim
            ), settled AS (
                UPDATE ingestion.collection_schedule AS schedule
                SET next_due_at = CASE WHEN NOT (@ArchiveRetry AND @Succeeded)
                        THEN finishing.finished_at + COALESCE(@RetrySeconds * interval '1 second', schedule.cadence) END,
                    attempts = CASE WHEN @Outcome = 'interrupted' THEN schedule.attempts - 1
                        WHEN @Outcome IN ('catch-up', 'analysis-pending') THEN 0
                        WHEN @RetrySeconds IS NULL AND schedule.cadence IS NOT NULL THEN 0
                        ELSE schedule.attempts END,
                    lease_token = NULL,
                    lease_expires_at = NULL,
                    last_outcome = @Outcome,
                    last_revision = @Revision,
                    last_finished_at = finishing.finished_at,
                    archive_end = COALESCE(@NextArchiveEnd, schedule.archive_end),
                    recent_through = GREATEST(@NextRecentThrough, schedule.recent_through),
                    last_succeeded_at = CASE WHEN @Succeeded THEN finishing.finished_at ELSE schedule.last_succeeded_at END
                FROM finishing
                WHERE (schedule.source, schedule.selector) = (finishing.source, finishing.selector)
                  AND schedule.lease_expires_at > finishing.finished_at
                  AND finishing.provider_expires_at > finishing.finished_at
                RETURNING schedule.last_finished_at, schedule.cadence
            ), deferred AS (
                INSERT INTO ingestion.collection_schedule AS pending (source, selector, provider, cadence, next_due_at, retry_for_recent)
                SELECT @Source, @ArchiveRetryPrefix || @DeferredArchiveSelector::text, @Provider,
                       COALESCE(settled.cadence, interval '1 day'),
                       settled.last_finished_at + COALESCE(settled.cadence, interval '1 day'), @DeferredRecent
                FROM settled WHERE @DeferredArchiveSelector::text IS NOT NULL
                ON CONFLICT (source, selector) DO UPDATE
                SET retry_for_recent = pending.retry_for_recent OR EXCLUDED.retry_for_recent,
                    next_due_at = COALESCE(pending.next_due_at, EXCLUDED.next_due_at)
                WHERE pending.next_due_at IS NULL OR (EXCLUDED.retry_for_recent AND NOT pending.retry_for_recent)
            ), released AS (
                UPDATE ingestion.collection_provider AS provider
                SET lease_token = NULL,
                    lease_expires_at = NULL,
                    blocked_until = GREATEST(provider.blocked_until,
                        settled.last_finished_at + @ProviderRetrySeconds * interval '1 second')
                FROM settled WHERE provider.provider = @Provider
            )
            SELECT EXISTS (SELECT FROM settled)
            """, new
        {
            lease.Source, lease.Selector, lease.Provider, lease.Token, completion.Outcome, completion.Revision,
            Succeeded = completion.Outcome is "accepted" or "unchanged" or "checked" or "superseded" or "withdrawn" or "no-result"
                || (lease.Source, completion.Outcome) == (AssembleeHearingConnector.Source, "analysis-queued"),
            completion.NextArchiveEnd, completion.NextRecentThrough, completion.DeferredArchiveSelector, completion.DeferredRecent,
            ArchiveRetry = lease.Selector.StartsWith(ArchivedPublicationWindow.RetryPrefix, StringComparison.Ordinal),
            ArchiveRetryPrefix = ArchivedPublicationWindow.RetryPrefix,
            RetrySeconds = completion.RetryDelay?.TotalSeconds,
            ProviderRetrySeconds = completion.ProviderRetryAfter?.TotalSeconds
        }, cancellationToken: cancellationToken));
    }

    // Take these locks after staging data and provider I/O, in the same order as claims and completion.
    public static async Task FenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CollectionLease lease,
        CancellationToken cancellationToken)
    {
        var current = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH provider_claim AS MATERIALIZED (
                SELECT provider, lease_expires_at FROM ingestion.collection_provider
                WHERE provider = @Provider AND lease_token = @Token
                FOR NO KEY UPDATE
            ), schedule_claim AS MATERIALIZED (
                SELECT LEAST(schedule.lease_expires_at, provider_claim.lease_expires_at) AS expires_at
                FROM ingestion.collection_schedule AS schedule CROSS JOIN provider_claim
                WHERE schedule.source = @Source AND schedule.selector = @Selector
                  AND schedule.provider = provider_claim.provider AND schedule.lease_token = @Token
                FOR UPDATE OF schedule
            )
            SELECT EXISTS (SELECT FROM schedule_claim WHERE expires_at > clock_timestamp())
            """, lease, transaction, cancellationToken: cancellationToken));
        if (!current)
            throw new CollectionLeaseLostException();
    }

    public async Task<IReadOnlyList<CollectionScheduleStatus>> StatusAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<CollectionScheduleStatus>(new CommandDefinition("""
            SELECT schedule.source AS "Source", schedule.selector AS "Selector", schedule.provider AS "Provider",
                schedule.cadence AS "Interval", schedule.next_due_at AS "NextDueAt",
                schedule.lease_expires_at AS "LeaseExpiresAt", provider.blocked_until AS "ProviderBlockedUntil",
                provider.lease_expires_at AS "ProviderLeaseExpiresAt", schedule.attempts AS "Attempts",
                schedule.last_outcome AS "LastOutcome", schedule.last_revision AS "LastRevision",
                schedule.last_started_at AS "LastStartedAt", schedule.last_finished_at AS "LastFinishedAt",
                schedule.last_succeeded_at AS "LastSucceededAt", NULLIF(accepted.revision, 0) AS "SourceAcceptedRevision",
                GREATEST(projected.revision, (SELECT max(scope.revision)
                    FROM knowledge.scope_projection AS scope WHERE scope.source = schedule.source)) AS "SourceProjectedRevision",
                schedule.archive_end AS "ArchiveEnd", schedule.recent_through AS "RecentThrough"
            FROM ingestion.collection_schedule AS schedule
            JOIN ingestion.collection_provider AS provider ON provider.provider = schedule.provider
            LEFT JOIN ingestion.source AS accepted ON accepted.key = schedule.source
            LEFT JOIN knowledge.source_projection AS projected ON projected.source = schedule.source
            ORDER BY schedule.source, schedule.selector
            """, cancellationToken: cancellationToken))).AsList();
    }

    public async Task<DateOnly?> OldestPendingAffiliationOpinionAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<DateOnly?>(new CommandDefinition("""
            SELECT min(after_on)
            FROM knowledge.pending_professional_affiliation
            HAVING min(after_on) IS NOT NULL
            """, cancellationToken: cancellationToken));
    }

    public async Task<CollectionProjectionBacklog> ProjectionBacklogAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<CollectionProjectionBacklog>(new CommandDefinition($"""
            SELECT count(*) AS "PendingProjections",
                   count(*) FILTER (WHERE {ActivePublication}) AS "ActivePendingProjections"
            {UnacknowledgedProjections}
            """, new { ObservationBatchAccepted.EventType, Consumer = ProjectionConsumer }, cancellationToken: cancellationToken));
    }

    private static (string[] Sources, string[] Selectors, string[] Providers) ScheduleKeys(
        IReadOnlyCollection<CollectionSchedule> schedules)
    {
        var configured = schedules as CollectionSchedule[] ?? schedules.ToArray();
        return (
            configured.Select(schedule => schedule.Source).ToArray(),
            configured.Select(schedule => schedule.Selector).ToArray(),
            configured.Select(schedule => schedule.Provider).ToArray());
    }
}
