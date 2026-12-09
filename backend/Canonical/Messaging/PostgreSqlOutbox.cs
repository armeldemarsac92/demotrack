using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Messaging;

internal sealed class PostgreSqlOutbox(NpgsqlDataSource dataSource)
{
    private const int LeaseSeconds = 30;
    private const int MaxAttempts = 8;
    private const string MissingProjectionReceipt = """
        NOT EXISTS (
            SELECT FROM events.consumer_receipts AS receipt
            WHERE receipt.consumer_name = @ConsumerName AND receipt.event_id = outbox.event_id
        )
        """;

    public static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, CancellationToken cancellationToken)
    {
        if (message != ObservationBatchAccepted.Create(message.ImportId, message.Source, message.Revision))
            throw new ArgumentException("The message ID and version must match the import event.", nameof(message));

        var parameters = new
        {
            ObservationBatchAccepted.EventType, message.EventId, message.ImportId, message.Source,
            message.Revision, message.ContractVersion
        };
        var inserted = await connection.ExecuteAsync(new CommandDefinition("""
            WITH recorded AS (
                INSERT INTO events.event_journal (event_id, event_type, import_id, source, revision, contract_version)
                VALUES (@EventId, @EventType, @ImportId, @Source, @Revision, @ContractVersion)
                ON CONFLICT (event_id) DO NOTHING
                RETURNING event_id
            )
            INSERT INTO events.outbox (event_id)
            SELECT event_id FROM recorded
            """, parameters, transaction, cancellationToken: cancellationToken));

        if (inserted == 0 && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM events.event_journal
                WHERE event_id = @EventId AND event_type = @EventType AND import_id = @ImportId
                    AND source = @Source AND revision = @Revision AND contract_version = @ContractVersion
            )
            """, parameters, transaction, cancellationToken: cancellationToken)))
        {
            throw new InvalidOperationException($"Event {message.EventId} already exists with different data.");
        }
    }

    public async Task<OutboxClaim?> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<OutboxClaim>(new CommandDefinition("""
            WITH candidate AS (
                SELECT event_id FROM events.outbox
                WHERE status = 'pending' AND available_at <= statement_timestamp()
                ORDER BY available_at, event_id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
            ), claimed AS (
                UPDATE events.outbox AS pending
                SET status = CASE WHEN attempts >= @MaxAttempts THEN 'failed' ELSE 'pending' END,
                    failed_at = CASE WHEN attempts >= @MaxAttempts THEN statement_timestamp() END,
                    last_failure = CASE WHEN attempts >= @MaxAttempts THEN 'lease_expired' ELSE last_failure END,
                    lease_token = CASE WHEN attempts < @MaxAttempts THEN @LeaseToken END,
                    available_at = statement_timestamp() + @LeaseSeconds * interval '1 second',
                    attempts = LEAST(attempts + 1, @MaxAttempts)
                FROM candidate
                WHERE pending.event_id = candidate.event_id
                RETURNING pending.event_id, pending.lease_token, pending.attempts, pending.projection_generation
            )
            SELECT journal.event_id AS "EventId", journal.import_id AS "ImportId", journal.source AS "Source",
                journal.revision AS "Revision", journal.contract_version AS "ContractVersion",
                journal.event_type AS "EventType", claimed.lease_token AS "LeaseToken", claimed.attempts AS "Attempts",
                claimed.projection_generation AS "ProjectionGeneration"
            FROM claimed
            JOIN events.event_journal AS journal USING (event_id)
            """, new { MaxAttempts, LeaseSeconds, LeaseToken = Guid.NewGuid() }, cancellationToken: cancellationToken));
    }

    public async Task<string?> SettleAsync(OutboxClaim claim, string? failure, bool retryable, CancellationToken cancellationToken)
    {
        var status = failure is null ? "published" : "failed";
        var retrySeconds = 0;
        if (failure is not null && retryable && claim.Attempts < MaxAttempts)
        {
            status = "pending";
            retrySeconds = Math.Min(240, 5 * (1 << (claim.Attempts - 1)));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE events.outbox
            SET status = @Status,
                available_at = statement_timestamp() + @RetrySeconds * interval '1 second',
                lease_token = NULL,
                published_at = CASE WHEN @Status = 'published' THEN statement_timestamp() END,
                failed_at = CASE WHEN @Status = 'failed' THEN statement_timestamp() END,
                last_failure = @Failure
            WHERE event_id = @EventId AND status = 'pending' AND lease_token = @LeaseToken
                AND available_at > statement_timestamp()
            """, new { Status = status, RetrySeconds = retrySeconds, Failure = failure, claim.EventId, claim.LeaseToken },
            cancellationToken: cancellationToken));
        return updated == 1 ? status : null;
    }

    public async Task ReleaseAsync(OutboxClaim claim, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE events.outbox
            SET available_at = statement_timestamp(), lease_token = NULL, attempts = attempts - 1
            WHERE event_id = @EventId AND status = 'pending' AND lease_token = @LeaseToken
                AND available_at > statement_timestamp()
            """, new { claim.EventId, claim.LeaseToken }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<FailedObservation>> RecentFailedObservationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<FailedObservation>(new CommandDefinition("""
            SELECT journal.event_id AS "EventId", journal.source AS "Source", journal.revision AS "Revision",
                journal.contract_version AS "ContractVersion", outbox.failed_at AS "FailedAt",
                outbox.attempts AS "Attempts", outbox.last_failure AS "LastFailure"
            FROM events.outbox AS outbox
            JOIN events.event_journal AS journal USING (event_id)
            WHERE outbox.status = 'failed' AND journal.event_type = @EventType
            ORDER BY outbox.failed_at DESC, journal.event_id
            LIMIT 20
            """, new { ObservationBatchAccepted.EventType }, cancellationToken: cancellationToken))).AsList();
    }

    public async Task<IReadOnlyList<PublishedObservationWithoutReceipt>> PublishedWithoutReceiptAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<PublishedObservationWithoutReceipt>(new CommandDefinition($"""
            SELECT journal.event_id AS "EventId", journal.source AS "Source", journal.revision AS "Revision",
                journal.contract_version AS "ContractVersion", outbox.published_at AS "PublishedAt",
                outbox.attempts AS "Attempts"
            FROM events.outbox AS outbox
            JOIN events.event_journal AS journal USING (event_id)
            WHERE outbox.status = 'published' AND outbox.projection_failed_at IS NULL
                AND journal.event_type = @EventType
                AND {MissingProjectionReceipt}
            ORDER BY outbox.published_at, journal.event_id
            LIMIT 20
            """, new { ObservationBatchAccepted.EventType, IdentityProjection.ConsumerName },
            cancellationToken: cancellationToken))).AsList();
    }

    public async Task RecordProjectionFailureAsync(ObservationBatchAccepted message, long generation, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE events.outbox AS outbox
            SET status = 'published', published_at = coalesce(outbox.published_at, statement_timestamp()),
                lease_token = NULL, failed_at = NULL, last_failure = NULL,
                projection_failed_at = statement_timestamp()
            FROM events.event_journal AS journal
            WHERE outbox.event_id = @EventId AND journal.event_id = outbox.event_id
                AND (journal.import_id, journal.source, journal.revision, journal.contract_version, journal.event_type) =
                    (@ImportId, @Source, @Revision, @ContractVersion, @EventType)
                AND outbox.projection_generation = @Generation AND outbox.projection_failed_at IS NULL
                AND {MissingProjectionReceipt}
            """, new
        {
            message.EventId, message.ImportId, message.Source, message.Revision, message.ContractVersion,
            ObservationBatchAccepted.EventType, Generation = generation, IdentityProjection.ConsumerName
        }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<FailedProjection>> RecentFailedProjectionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await connection.QueryAsync<FailedProjection>(new CommandDefinition($"""
            SELECT journal.event_id AS "EventId", journal.source AS "Source", journal.revision AS "Revision",
                journal.contract_version AS "ContractVersion", outbox.projection_failed_at AS "FailedAt"
            FROM events.outbox AS outbox
            JOIN events.event_journal AS journal USING (event_id)
            WHERE journal.event_type = @EventType AND outbox.projection_failed_at IS NOT NULL
                AND {MissingProjectionReceipt}
            ORDER BY outbox.projection_failed_at DESC, journal.event_id
            LIMIT 20
            """, new { ObservationBatchAccepted.EventType, IdentityProjection.ConsumerName },
            cancellationToken: cancellationToken))).AsList();
    }

    public async Task<bool> RetryObservationAsync(Guid eventId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE events.outbox AS outbox
            SET status = 'pending', attempts = 0, available_at = clock_timestamp(),
                published_at = NULL, failed_at = NULL, last_failure = NULL,
                projection_failed_at = NULL, projection_generation = outbox.projection_generation + 1
            FROM events.event_journal AS journal
            WHERE outbox.event_id = @EventId AND journal.event_id = outbox.event_id
                AND journal.event_type = @EventType AND journal.contract_version = @CurrentVersion
                AND (outbox.status = 'failed' OR (outbox.status = 'published' AND {MissingProjectionReceipt}))
            """, new
        {
            EventId = eventId, ObservationBatchAccepted.EventType, ObservationBatchAccepted.CurrentVersion,
            IdentityProjection.ConsumerName
        }, cancellationToken: cancellationToken));
        return updated == 1;
    }
}

internal sealed record OutboxClaim(Guid EventId, Guid ImportId, string Source, long Revision,
    int ContractVersion, string EventType, Guid? LeaseToken, int Attempts, long ProjectionGeneration);

internal sealed record FailedObservation(Guid EventId, string Source, long Revision, int ContractVersion,
    DateTime FailedAt, int Attempts, string LastFailure);

internal sealed record PublishedObservationWithoutReceipt(Guid EventId, string Source, long Revision,
    int ContractVersion, DateTime PublishedAt, int Attempts);

internal sealed record FailedProjection(Guid EventId, string Source, long Revision, int ContractVersion, DateTime FailedAt);
