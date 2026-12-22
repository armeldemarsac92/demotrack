using System.Diagnostics.CodeAnalysis;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class EnrichmentQueue(NpgsqlDataSource dataSource)
{
    private const int LeaseSeconds = 120;
    internal const int MaxAttempts = 6;

    internal const string ProviderReady = """
        NOT EXISTS (SELECT FROM knowledge.enrichment_provider_cooldown
                    WHERE provider = @Kind AND blocked_until > statement_timestamp())
        """;

    // The provider's deadline still applies if the triggering claim was superseded.
    internal const string Cooldown = """
        cooldown AS (
            INSERT INTO knowledge.enrichment_provider_cooldown AS provider (provider, blocked_until)
            SELECT @Kind, @BlockedUntil::timestamptz WHERE @BlockedUntil IS NOT NULL
            ON CONFLICT (provider) DO UPDATE
            SET blocked_until = greatest(provider.blocked_until, EXCLUDED.blocked_until)
        )
        """;

    private const string LockClaimLease = """
        SELECT lease_expires_at, continuation
        FROM knowledge.enrichment_request
        WHERE (kind, request_key, lease_token, input_revision, documentary_generation) =
              (@Kind, @RequestKey, @LeaseToken, @InputRevision, @DocumentaryGeneration)
        FOR UPDATE
        """;

    // A caller may opt in to recover old temporary failures that were left without a deadline.
    // Never reclaim a continuation here. It can represent a paid submission.
    internal async Task RecoverExpiredAsync(string kind, int size, int retryHours, [ConstantExpected] string eligible,
        CancellationToken token, string[]? stalledOutcomes = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var recovered = await connection.ExecuteAsync(new CommandDefinition($"""
            WITH expired AS MATERIALIZED (
                SELECT r.request_key, r.input_revision, r.documentary_generation
                FROM knowledge.enrichment_request AS r
                CROSS JOIN LATERAL ({eligible} LIMIT 1) AS live
                WHERE r.kind = @kind AND r.attempts = @MaxAttempts AND r.continuation IS NULL
                  AND ((r.outcome IS NULL AND r.lease_token IS NOT NULL
                        AND r.lease_expires_at <= statement_timestamp() AND r.next_attempt_at <= statement_timestamp())
                    OR (r.outcome = ANY(@stalled) AND r.lease_token IS NULL AND r.lease_expires_at IS NULL
                        AND r.next_attempt_at IS NULL AND r.analysis_budget_wait_usd IS NULL))
                ORDER BY r.lease_expires_at, r.request_key
                LIMIT @size FOR UPDATE OF r SKIP LOCKED
            )
            UPDATE knowledge.enrichment_request AS request
            SET outcome = 'retry', attempts = 0, lease_token = NULL, lease_expires_at = NULL,
                next_attempt_at = greatest(
                    coalesce(request.lease_expires_at + @retryHours * interval '1 hour', statement_timestamp()),
                    (SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = @kind))
            FROM expired
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation)
                = (@kind, expired.request_key, expired.input_revision, expired.documentary_generation)
            """, new { kind, MaxAttempts, size, retryHours, stalled = stalledOutcomes ?? [] }, cancellationToken: token));
        if (recovered > 0)
            ReportExhaustion(kind, recovered);
    }

    public async Task<EnrichmentClaim?> ClaimAsync(string kind, CancellationToken token, string? requestKey = null,
        bool requireAdmission = false, bool archivedOnly = true)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<EnrichmentClaim>(new CommandDefinition($"""
            WITH candidate AS (
                SELECT request.kind, request.request_key, attempt.status AS analysis_status
                FROM knowledge.enrichment_request AS request
                LEFT JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = CASE
                    WHEN pg_input_is_valid(request.continuation, 'uuid')
                    THEN request.continuation::uuid END
                WHERE request.kind = @Kind AND (NOT @requireAdmission OR request.admission_event_id IS NOT NULL)
                  AND (CAST(@requestKey AS text) IS NULL OR
                       (request.request_key = @requestKey AND (NOT @archivedOnly OR attempt.status = 'response_received')))
                  AND (request.lease_expires_at IS NULL OR request.lease_expires_at <= statement_timestamp())
                  AND attempt.payload_redacted_at IS NULL
                  AND (attempt.status = 'response_received' OR (
                      (request.continuation IS NULL OR attempt.status IN ('retryable_failure', 'permanent_failure'))
                      AND request.attempts < @MaxAttempts
                      AND {ProviderReady}
                      AND ((request.analysis_budget_wait_usd IS NULL AND request.next_attempt_at <= statement_timestamp())
                           OR (request.analysis_budget_wait_usd IS NOT NULL AND (
                               COALESCE((SELECT budget.settled_usd + budget.reserved_usd
                                         FROM knowledge.document_analysis_daily_budget AS budget
                                         WHERE budget.budget_day = (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date), 0)
                                   + request.analysis_budget_wait_usd <= @DailyLimitUsd
                               OR EXISTS (SELECT FROM knowledge.document_analysis_attempt AS reusable
                                          WHERE reusable.reuse_key = request.analysis_budget_wait_key
                                            AND reusable.status = 'response_received' AND reusable.payload_redacted_at IS NULL)
                           )))
                  ))
                ORDER BY request.priority DESC, request.next_attempt_at, request.request_key
                LIMIT 1
                FOR UPDATE OF request SKIP LOCKED
            )
            UPDATE knowledge.enrichment_request AS request
            SET lease_token = @LeaseToken,
                lease_expires_at = clock_timestamp() + @LeaseSeconds * interval '1 second',
                next_attempt_at = statement_timestamp(),
                attempts = LEAST(request.attempts + 1, @MaxAttempts),
                outcome = NULL,
                continuation = CASE WHEN candidate.analysis_status = 'response_received'
                    THEN request.continuation END,
                analysis_budget_wait_usd = NULL,
                analysis_budget_wait_key = NULL
            FROM candidate
            WHERE (request.kind, request.request_key) = (candidate.kind, candidate.request_key)
            RETURNING request.kind AS "Kind", request.request_key AS "RequestKey", request.input_revision AS "InputRevision",
                request.attempts AS "Attempts", request.lease_token AS "LeaseToken", request.documentary_generation AS "DocumentaryGeneration",
                request.continuation AS "Continuation", request.admission_event_id AS "AdmissionEventId"
            """, new { Kind = kind, requestKey, requireAdmission, archivedOnly, LeaseToken = Guid.NewGuid(), LeaseSeconds, MaxAttempts, OpenAiBudget.DailyLimitUsd },
            cancellationToken: token));
    }

    public static Task<bool> LockCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EnrichmentClaim claim, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition($"""
        WITH locked AS MATERIALIZED ({LockClaimLease})
        SELECT EXISTS (SELECT FROM locked WHERE lease_expires_at > clock_timestamp()
            AND continuation IS NOT DISTINCT FROM @Continuation)
        """, new { claim.Kind, claim.RequestKey, claim.LeaseToken, claim.InputRevision, claim.DocumentaryGeneration, claim.Continuation },
        transaction, cancellationToken: token));

    public async Task<bool> FinishAsync(EnrichmentClaim claim, string outcome, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await FinishAsync(connection, null, claim, outcome, null, false, token);
    }

    internal static async Task<bool> FinishAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        EnrichmentClaim claim, string outcome, DateTimeOffset? next, bool retry, CancellationToken token,
        DateTimeOffset? nextCycle = null, DateTimeOffset? blockedUntil = null)
    {
        // The provider's Retry-After applies to every claim. A new cycle only delays this one.
        var exhausted = retry && claim.Attempts >= MaxAttempts;
        // Exhaustion may postpone a retry, but must never erase its deadline.
        var due = exhausted && (next is null || nextCycle > next) ? nextCycle : next;
        var finished = await connection.ExecuteAsync(new CommandDefinition($"""
            WITH locked AS MATERIALIZED ({LockClaimLease}), {Cooldown}
            UPDATE knowledge.enrichment_request AS request
            SET outcome = @Outcome, continuation = NULL,
                next_attempt_at = @due,
                attempts = CASE WHEN @reset THEN 0 ELSE attempts END,
                lease_token = NULL, lease_expires_at = NULL,
                analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
            FROM locked
            WHERE (request.kind, request.request_key) = (@Kind, @RequestKey)
              AND locked.lease_expires_at > clock_timestamp()
              AND NOT EXISTS (
                  SELECT FROM knowledge.document_analysis_attempt
                  WHERE id = CASE WHEN pg_input_is_valid(locked.continuation, 'uuid') THEN locked.continuation::uuid END
                    AND status IN ('submission_started', 'outcome_unknown')
              )
            """, new
        {
            claim.Kind,
            claim.RequestKey,
            claim.LeaseToken,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            Outcome = outcome,
            BlockedUntil = blockedUntil ?? (retry && outcome == "rate-limited" ? next : null),
            due,
            reset = due is not null && (!retry || exhausted)
        }, transaction, cancellationToken: token));
        if (finished == 1 && exhausted && due is not null)
            ReportExhaustion(claim.Kind, 1);
        return finished == 1;
    }

    private static void ReportExhaustion(string kind, int count) =>
        Telemetry.ProviderErrors.Add(count, new KeyValuePair<string, object?>("source", kind),
            new KeyValuePair<string, object?>("reason", "retry-cycle-exhausted"));
}

internal sealed record EnrichmentClaim(string Kind, string RequestKey, long InputRevision, int Attempts, Guid LeaseToken,
    long DocumentaryGeneration, string? Continuation = null, Guid? AdmissionEventId = null)
{
    public override string ToString() => $"{nameof(EnrichmentClaim)} {{ Kind = {Kind}, Attempts = {Attempts} }}";
}
