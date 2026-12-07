using Demotrack.Events;

namespace Demotrack.Graph;

internal sealed record OutboxReservation(
    Guid EventId, string? ClaimId, long Attempt, bool DeadLettered, SourceSnapshotValidated? Message,
    PersonIdentityChange? IdentityChange, string? TraceParent, string? TraceState);

internal sealed record OutboxBacklog(long Count, long AgeSeconds);

internal sealed partial class GraphStore
{
    public async Task<OutboxReservation?> ClaimOutboxAsync(int maxAttempts, TimeSpan lease, CancellationToken token)
    {
        // The temporary property takes a write lock. Recheck availability after acquiring it.
        var rows = await ExecuteAsync(
            """
            MATCH (candidate:OutboxMessage)
            WHERE candidate.status IN ['pending', 'publishing'] AND candidate.availableAt <= datetime.realtime()
            WITH candidate.id AS id ORDER BY candidate.availableAt, candidate.createdAt, id LIMIT 1
            MATCH (message:OutboxMessage {id: id})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message, datetime.realtime() AS now
            WHERE message.status IN ['pending', 'publishing'] AND message.availableAt <= now
            WITH message, now, message.attempts - coalesce(message.confirmedAttempt, 0) >= $maxAttempts AS exhausted
            SET message.lastFailure = CASE WHEN message.status = 'publishing' OR exhausted
                                           THEN 'lease_expired' ELSE message.lastFailure END,
                message.status = CASE WHEN exhausted THEN 'dead_letter' ELSE 'publishing' END,
                message.attempts = CASE WHEN exhausted THEN message.attempts ELSE message.attempts + 1 END,
                message.claimId = CASE WHEN NOT exhausted THEN randomUUID() END,
                message.availableAt = CASE WHEN NOT exhausted THEN now + duration({milliseconds: $leaseMilliseconds}) END,
                message.deadLetteredAt = CASE WHEN exhausted THEN now END
            WITH message, exhausted
            OPTIONAL MATCH (event:DomainEvent {id: message.id, schemaVersion: 1})
            RETURN message.id AS eventId, message.claimId AS claimId,
                   message.attempts - coalesce(message.confirmedAttempt, 0) AS attempt, exhausted,
                   event.eventType AS eventType, coalesce(event.canonicalId, event.aggregateId) AS canonicalId,
                   event.source AS source, event.sourceDocumentId AS sourceDocumentId,
                   event.aggregateSequence AS sequence, event.traceParent AS traceParent, event.traceState AS traceState
            """,
            new { maxAttempts, leaseMilliseconds = (long)lease.TotalMilliseconds }, write: true, token);
        if (rows.Count == 0) return null;

        var row = rows[0];
        var eventId = Guid.ParseExact((string)row["eventId"], "D");
        var message = row["eventType"] as string == "SourceSnapshotValidated"
            && row["source"] is string source && row["sourceDocumentId"] is string documentId
            && row["sequence"] is long sequence
            ? new SourceSnapshotValidated(eventId, source, documentId, sequence)
            : null;
        var identityChange = row["eventType"] as string is "PersonIdentityLinked" or "PersonIdentityLinkRevoked"
            && row["canonicalId"] is string canonicalId && row["sequence"] is long identitySequence
            ? new PersonIdentityChange(eventId, canonicalId, identitySequence)
            : null;
        return new OutboxReservation(eventId, row["claimId"] as string, (long)row["attempt"], (bool)row["exhausted"], message,
            identityChange,
            row["traceParent"] as string, row["traceState"] as string);
    }

    public async Task<bool> SettleOutboxAsync(
        OutboxReservation reservation, string? failure, TimeSpan? retryDelay, CancellationToken token)
    {
        var status = retryDelay.HasValue ? "pending" : failure is null ? "published" : "dead_letter";
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {id: $eventId})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message, datetime.realtime() AS now
            WHERE message.status = 'publishing' AND message.claimId = $claimId AND message.availableAt > now
            SET message.status = $status,
                message.availableAt = CASE WHEN $status = 'pending' THEN now + duration({milliseconds: $retryMilliseconds}) END,
                message.publishedAt = CASE WHEN $status = 'published' THEN now END,
                message.deadLetteredAt = CASE WHEN $status = 'dead_letter' THEN now END,
                message.lastFailure = $failure
            REMOVE message.claimId
            FOREACH (_ IN CASE WHEN $status = 'published' THEN [1] ELSE [] END |
                SET message.confirmedAttempt = message.attempts)
            RETURN message.id AS id
            """,
            new
            {
                eventId = reservation.EventId.ToString("D"), claimId = reservation.ClaimId, status, failure,
                retryMilliseconds = (long)(retryDelay?.TotalMilliseconds ?? 0)
            }, write: true, token);
        return rows.Count != 0;
    }

    public async Task<bool> RequeueOutboxAsync(Guid eventId, CancellationToken token, bool includePublished = false)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {id: $eventId})
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message
            WHERE (message.status = 'dead_letter' OR message.projectionDeadLetteredAt IS NOT NULL
                OR message.projectionRecoveryExhaustedAt IS NOT NULL
                OR ($includePublished AND message.status = 'published'))
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= datetime.realtime())
            SET message.status = 'pending', message.attempts = 0, message.availableAt = datetime.realtime()
            REMOVE message.claimId, message.publishedAt, message.deadLetteredAt, message.lastFailure,
                message.confirmedAttempt, message.projectionClaimId, message.projectionLeaseUntil,
                message.projectionRecoveries, message.projectionFailure, message.projectionDeadLetteredAt,
                message.projectionStartedAt, message.projectionRecoveryExhaustedAt
            RETURN message.id AS id
            """, new { eventId = eventId.ToString("D"), includePublished }, write: true, token);
        return rows.Count != 0;
    }

    public async Task<long> RecoverUnprojectedOutboxAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage {status: 'published'})
            WHERE message.projectionDeadLetteredAt IS NULL
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= datetime.realtime())
                AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
            WITH message ORDER BY message.publishedAt, message.id LIMIT 100
            SET message._writeLock = true
            REMOVE message._writeLock
            WITH message
            WHERE message.status = 'published' AND message.projectionDeadLetteredAt IS NULL
                AND (message.projectionLeaseUntil IS NULL OR message.projectionLeaseUntil <= datetime.realtime())
                AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) }
            SET message.status = 'pending', message.attempts = 0, message.availableAt = datetime.realtime()
            REMOVE message.publishedAt, message.lastFailure, message.confirmedAttempt,
                message.projectionClaimId, message.projectionLeaseUntil, message.projectionRecoveries, message.projectionFailure,
                message.projectionStartedAt, message.projectionRecoveryExhaustedAt
            RETURN count(message) AS count
            """, null, write: true, token);
        return (long)rows.Single()["count"];
    }

    public async Task<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (message:OutboxMessage)
            WHERE message.status IN ['pending', 'publishing']
                OR (message.status = 'published' AND message.projectionDeadLetteredAt IS NULL
                    AND NOT EXISTS { MATCH (:ProcessedMessage {id: message.id}) })
            WITH count(message) AS count, min(message.createdAt) AS oldest
            RETURN count, coalesce(duration.inSeconds(oldest, datetime.realtime()).seconds, 0) AS ageSeconds
            """, null, write: false, token);
        var row = rows.Single();
        return new OutboxBacklog((long)row["count"], (long)row["ageSeconds"]);
    }
}
