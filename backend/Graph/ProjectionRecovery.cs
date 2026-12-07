namespace Demotrack.Graph;

internal sealed record ProjectionRecovery(Guid EventId, string Outcome);

internal sealed partial class GraphStore
{
    public async Task<string?> ClaimProjectionAsync(Guid eventId, TimeSpan lease, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {id: $eventId})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message, datetime.realtime() AS now
            WHERE message.projectionDeadLetteredAt IS NULL
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= now)
                AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
            SET message.projectionClaimId = randomUUID(),
                message.projectionLeaseUntil = now + duration({seconds: $leaseSeconds}),
                message.projectionStartedAt = now
            RETURN message.projectionClaimId AS claimId
            """,
            new { eventId = eventId.ToString("D"), leaseSeconds = (long)lease.TotalSeconds }, write: true, token);
        return (string?)rows.SingleOrDefault()?["claimId"];
    }

    public async Task<bool> RenewProjectionAsync(Guid eventId, string claimId, TimeSpan lease, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {id: $eventId})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message, datetime.realtime() AS now
            WHERE message.projectionClaimId = $claimId AND message.projectionLeaseUntil > now
            SET message.projectionLeaseUntil = now + duration({seconds: $leaseSeconds})
            RETURN message.id AS id
            """,
            new { eventId = eventId.ToString("D"), claimId, leaseSeconds = (long)lease.TotalSeconds }, write: true, token);
        return rows.Count != 0;
    }

    public async Task FinishProjectionAsync(Guid eventId, string claimId, string? failure, CancellationToken token)
    {
        await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {id: $eventId})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message WHERE message.projectionClaimId = $claimId
            SET message.projectionFailure =
                CASE WHEN NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
                    THEN coalesce($failure, 'receipt_missing') END
            FOREACH (_ IN CASE WHEN message.projectionRecoveryExhaustedAt IS NOT NULL THEN [1] ELSE [] END |
                SET message.projectionDeadLetteredAt =
                    CASE WHEN message.projectionFailure IS NOT NULL THEN datetime.realtime() END
                REMOVE message.projectionRecoveryExhaustedAt
            )
            REMOVE message.projectionClaimId, message.projectionLeaseUntil
            """, new { eventId = eventId.ToString("D"), claimId, failure }, write: true, token);
    }

    public async Task<IReadOnlyList<ProjectionRecovery>> ReconcileUnprojectedOutboxAsync(
        int[] graceSecondsByAttempt, CancellationToken token)
    {
        // The last delay applies to the final delivery, after which there is no further automatic recovery.
        var maxRecoveries = graceSecondsByAttempt.Length - 1;
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {status: 'published'})
            WHERE message.publishedAt <= datetime.realtime() - duration({seconds: $initialGraceSeconds})
                AND message.projectionDeadLetteredAt IS NULL
                AND (message.projectionRecoveryExhaustedAt IS NULL OR message.projectionClaimId IS NOT NULL)
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= datetime.realtime())
                AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
            WITH message, coalesce(message.projectionRecoveries, 0) AS recoveries
            WITH message, CASE WHEN recoveries >= $maxRecoveries THEN $maxRecoveries ELSE recoveries END AS attempt
            WHERE message.publishedAt <= datetime.realtime() - duration({seconds: $graceSecondsByAttempt[attempt]})
            WITH message, message.publishedAt AS publishedAt
            ORDER BY publishedAt, message.id LIMIT 100
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message, publishedAt, datetime.realtime() AS now
            WHERE message.status = 'published' AND message.publishedAt = publishedAt
                AND message.projectionDeadLetteredAt IS NULL
                AND (message.projectionRecoveryExhaustedAt IS NULL OR message.projectionClaimId IS NOT NULL)
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= now)
                AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
            WITH message, now, coalesce(message.projectionRecoveries, 0) AS recoveries
            WITH message, now, recoveries, CASE
                WHEN recoveries < $maxRecoveries THEN 'projection_requeued'
                WHEN message.projectionStartedAt IS NULL THEN 'projection_awaiting_delivery'
                ELSE 'projection_dead_letter' END AS outcome
            SET message.projectionFailure = CASE WHEN message.projectionClaimId IS NOT NULL THEN 'lease_expired'
                    ELSE coalesce(message.projectionFailure, 'receipt_timeout') END,
                message.projectionDeadLetteredAt = CASE WHEN outcome = 'projection_dead_letter' THEN now END,
                message.projectionRecoveryExhaustedAt = CASE WHEN outcome = 'projection_awaiting_delivery' THEN now END,
                message.projectionRecoveries = CASE WHEN outcome = 'projection_requeued' THEN recoveries + 1 ELSE recoveries END
            REMOVE message.projectionClaimId, message.projectionLeaseUntil
            FOREACH (_ IN CASE WHEN outcome = 'projection_requeued' THEN [1] ELSE [] END |
                SET message.status = 'pending', message.availableAt = now,
                    message.confirmedAttempt = coalesce(message.confirmedAttempt, message.attempts)
            )
            RETURN message.id AS eventId, outcome
            """,
            new { initialGraceSeconds = graceSecondsByAttempt[0], graceSecondsByAttempt, maxRecoveries },
            write: true, token);
        return rows.Select(row => new ProjectionRecovery(Guid.ParseExact((string)row["eventId"], "D"),
            (string)row["outcome"])).ToArray();
    }
}
