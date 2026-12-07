namespace Demotrack.Graph;

internal sealed record SourceScheduleClaim(string Source, string Id);

internal sealed record SourceCheckObservation(
    string Source, bool Succeeded, SourceValidator? Validator, DateTimeOffset? AttemptedAt = null);

internal sealed partial class GraphStore
{
    private const string SourceScheduleAvailable = """
        (schedule.leaseUntil IS NULL OR schedule.leaseUntil <= now)
        AND (schedule.providerRetryAt IS NULL OR schedule.providerRetryAt <= now)
        AND ($candidateSpacingSeconds = 0 OR schedule.id <> $candidateSource OR schedule.lastAttemptAt IS NULL
            OR schedule.lastAttemptAt <= now - duration({seconds: $candidateSpacingSeconds}))
        """;

    public async Task PrepareSourceSchedulesAsync(
        IReadOnlyDictionary<string, int> cadences, int hourUtc, bool updateExisting, CancellationToken token)
    {
        await ExecuteAsync(
            """
            UNWIND $sources AS source
            WITH source, datetime.realtime('+00:00') AS now ORDER BY source.id
            MERGE (schedule:SourceSchedule {id: source.id})
            ON CREATE SET schedule.nextDueAt = datetime.truncate('day', now, {hour: $hourUtc}),
                schedule.hourUtc = $hourUtc, schedule.cadenceDays = source.cadenceDays, schedule.consecutiveFailures = 0
            WITH schedule, source, now WHERE $updateExisting
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, source, now
            WHERE schedule.hourUtc <> $hourUtc OR schedule.cadenceDays <> source.cadenceDays
            WITH schedule, source, now, datetime.truncate('day', coalesce(schedule.lastSuccessAt, now), {hour: $hourUtc}) AS slot
            SET schedule.nextDueAt = CASE
                    WHEN schedule.consecutiveFailures > 0 OR schedule.claimId IS NOT NULL THEN schedule.nextDueAt
                    WHEN schedule.lastSuccessAt IS NULL THEN slot
                    ELSE slot + duration({days: source.cadenceDays - CASE WHEN schedule.lastSuccessAt < slot THEN 1 ELSE 0 END})
                END,
                schedule.hourUtc = $hourUtc, schedule.cadenceDays = source.cadenceDays
            """,
            new
            {
                hourUtc, updateExisting,
                sources = cadences.Select(entry => new Dictionary<string, object>
                {
                    ["id"] = entry.Key, ["cadenceDays"] = entry.Value
                }).ToArray()
            }, write: true, token);
    }

    public async Task<string[]> ReadySourceSchedulesAsync(
        string[] sources, string? forceSince, int limit, TimeSpan candidateSpacing, CancellationToken token,
        int? overdueSeconds = null)
    {
        var rows = await ExecuteAsync(
            $$"""
            UNWIND range(0, size($sources) - 1) AS priority
            MATCH (schedule:SourceSchedule {id: $sources[priority]})
            WITH schedule, priority, datetime.realtime('+00:00') AS now,
                CASE WHEN schedule.consecutiveFailures = 0 AND schedule.requestedAt IS NOT NULL
                    AND (schedule.lastAttemptAt IS NULL OR schedule.lastAttemptAt < schedule.requestedAt)
                    THEN schedule.requestedAt END AS requestedAt,
                CASE WHEN $forceSince IS NOT NULL
                    AND (schedule.lastAttemptAt IS NULL OR schedule.lastAttemptAt < datetime($forceSince))
                    THEN datetime($forceSince) END AS forcedAt
            WHERE {{SourceScheduleAvailable}}
                AND (schedule.claimId IS NOT NULL OR schedule.nextDueAt <= now OR
                    requestedAt IS NOT NULL OR forcedAt IS NOT NULL)
            WITH schedule, priority, now, CASE
                WHEN $overdueSeconds IS NULL OR schedule.claimId IS NOT NULL
                    THEN coalesce(schedule.leaseUntil, schedule.nextDueAt)
                ELSE reduce(due = schedule.nextDueAt, trigger IN [requestedAt, forcedAt] |
                    CASE WHEN trigger IS NOT NULL AND (due IS NULL OR trigger < due) THEN trigger ELSE due END)
                END AS dueAt
            WHERE $overdueSeconds IS NULL OR dueAt <= now - duration({seconds: $overdueSeconds})
            RETURN schedule.id AS source
            ORDER BY dueAt, priority
            LIMIT $limit
            """,
            new
            {
                sources, forceSince, limit, overdueSeconds, candidateSource = IdentityCandidateSchedule,
                candidateSpacingSeconds = (long)candidateSpacing.TotalSeconds
            }, write: false, token);
        return rows.Select(row => (string)row["source"]).ToArray();
    }

    public async Task<SourceScheduleClaim?> ClaimSourceScheduleAsync(
        string source, string? forceSince, TimeSpan lease, TimeSpan candidateSpacing, CancellationToken token)
    {
        // Take the node's write lock before rechecking the deadline and ownership.
        var rows = await ExecuteAsync(
            $$"""
            MATCH (schedule:SourceSchedule {id: $source})
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, datetime.realtime('+00:00') AS now
            WHERE {{SourceScheduleAvailable}}
                AND (schedule.claimId IS NOT NULL OR schedule.nextDueAt <= now OR
                     (schedule.consecutiveFailures = 0 AND schedule.requestedAt IS NOT NULL AND
                        (schedule.lastAttemptAt IS NULL OR schedule.lastAttemptAt < schedule.requestedAt)) OR
                     ($forceSince IS NOT NULL AND (schedule.lastAttemptAt IS NULL OR schedule.lastAttemptAt < datetime($forceSince))))
            WITH schedule, now, schedule.claimId IS NOT NULL AS expired
            SET schedule.lastAttemptAt = now, schedule.claimId = randomUUID(),
                schedule.leaseUntil = now + duration({seconds: $leaseSeconds}),
                schedule.consecutiveFailures = schedule.consecutiveFailures + CASE WHEN expired THEN 1 ELSE 0 END,
                schedule.lastFailure = CASE WHEN expired THEN 'lease_expired' ELSE schedule.lastFailure END,
                schedule.lastFailureAt = CASE WHEN expired THEN now ELSE schedule.lastFailureAt END
            RETURN schedule.claimId AS claimId
            """,
            new
            {
                source, forceSince, leaseSeconds = (long)lease.TotalSeconds, candidateSource = IdentityCandidateSchedule,
                candidateSpacingSeconds = (long)candidateSpacing.TotalSeconds
            }, write: true, token);
        return rows.Count == 0 ? null : new SourceScheduleClaim(source, (string)rows[0]["claimId"]);
    }

    public async Task<bool> RenewSourceScheduleAsync(
        SourceScheduleClaim claim, TimeSpan lease, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (schedule:SourceSchedule {id: $source})
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, datetime.realtime('+00:00') AS now
            WHERE schedule.claimId = $claimId AND schedule.leaseUntil > now
            SET schedule.leaseUntil = now + duration({seconds: $leaseSeconds})
            RETURN schedule.id AS source
            """,
            new { source = claim.Source, claimId = claim.Id, leaseSeconds = (long)lease.TotalSeconds }, write: true, token);
        return rows.Count != 0;
    }

    public async Task StoreSourceRetryAfterAsync(SourceScheduleClaim claim, TimeSpan delay, CancellationToken token)
    {
        await ExecuteAsync(
            """
            MATCH (schedule:SourceSchedule {id: $source})
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, datetime.realtime('+00:00') + duration({seconds: $seconds}) AS deadline
            WHERE schedule.claimId = $claimId
                AND (schedule.providerRetryAt IS NULL OR schedule.providerRetryAt < deadline)
            SET schedule.providerRetryAt = deadline
            """,
            new { source = claim.Source, claimId = claim.Id, seconds = (long)Math.Ceiling(delay.TotalSeconds) },
            write: true, token);
    }

    public async Task<bool> CompleteSourceScheduleAsync(SourceScheduleClaim claim, string? failure,
        IReadOnlyList<SourceCheckObservation> observations, CancellationToken token, TimeSpan? followUpAfter = null)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (schedule:SourceSchedule {id: $source})
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, datetime.realtime('+00:00') AS now
            WHERE schedule.claimId = $claimId AND schedule.leaseUntil > now
            WITH schedule, now, datetime.truncate('day', now, {hour: schedule.hourUtc}) AS slot,
                CASE WHEN $failure IS NULL THEN 0 WHEN $failure = 'interrupted' THEN schedule.consecutiveFailures
                     ELSE schedule.consecutiveFailures + 1 END AS failures
            WITH schedule, now, failures,
                CASE WHEN $followUpSeconds IS NOT NULL THEN now + duration({seconds: $followUpSeconds}) END AS followUpAt,
                CASE
                    WHEN $failure IS NULL
                    THEN slot + duration({days: schedule.cadenceDays - CASE WHEN now < slot THEN 1 ELSE 0 END})
                    WHEN $failure = 'interrupted' THEN now
                    ELSE now + duration({minutes: CASE WHEN failures >= 8 THEN 360
                        ELSE toInteger(5 * 2 ^ (failures - 1)) END})
                END AS regularDueAt
            WITH schedule, now, failures, CASE WHEN $failure IS NULL AND followUpAt < regularDueAt
                THEN followUpAt ELSE regularDueAt END AS dueAt
            SET schedule.lastOutcome = CASE WHEN $failure IS NULL THEN 'checked'
                    WHEN $failure = 'interrupted' THEN 'interrupted' ELSE 'failed' END,
                schedule.lastSuccessAt = CASE WHEN $failure IS NULL THEN now ELSE schedule.lastSuccessAt END,
                schedule.lastFailureAt = CASE WHEN $failure IS NULL OR $failure = 'interrupted'
                    THEN schedule.lastFailureAt ELSE now END,
                schedule.lastFailure = CASE WHEN $failure = 'interrupted' THEN schedule.lastFailure
                    ELSE coalesce($failure, schedule.lastFailure) END,
                schedule.consecutiveFailures = CASE
                    WHEN $failure = 'awaiting_reference' AND schedule.requestedAt > schedule.lastAttemptAt THEN 0
                    ELSE failures END,
                schedule.nextDueAt = CASE WHEN schedule.providerRetryAt > dueAt THEN schedule.providerRetryAt ELSE dueAt END
            REMOVE schedule.claimId, schedule.leaseUntil
            FOREACH (_ IN CASE WHEN schedule.providerRetryAt <= now THEN [1] ELSE [] END |
                REMOVE schedule.providerRetryAt)
            FOREACH (observation IN $observations |
                MERGE (check:SyncCheck {source: observation.source})
                SET check._writeLock = true
                REMOVE check._writeLock
                FOREACH (_ IN CASE WHEN observation.attemptedAt IS NULL OR check.checkedAt IS NULL
                    OR datetime(check.checkedAt) < datetime(observation.attemptedAt) THEN [1] ELSE [] END |
                    SET check.checkedAt = coalesce(observation.attemptedAt, toString(now)),
                        check.status = observation.status
                    FOREACH (_ IN CASE WHEN observation.acceptValidator THEN [1] ELSE [] END |
                        SET check.etag = observation.etag, check.lastModified = observation.lastModified)))
            RETURN schedule.id AS source
            """,
            new
            {
                source = claim.Source, claimId = claim.Id, failure,
                followUpSeconds = followUpAfter is { } delay ? (long?)Math.Ceiling(delay.TotalSeconds) : null,
                observations = observations.Select(observation => new Dictionary<string, object?>
                {
                    ["source"] = observation.Source,
                    ["status"] = observation.Succeeded ? "checked" : "failed",
                    ["attemptedAt"] = observation.AttemptedAt?.ToString("O"),
                    ["acceptValidator"] = observation.Validator is not null,
                    ["etag"] = observation.Validator?.Etag,
                    ["lastModified"] = observation.Validator?.LastModified
                }).ToArray()
            }, write: true, token);
        return rows.Count != 0;
    }
}
