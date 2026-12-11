using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class EnrichmentQueue(NpgsqlDataSource dataSource)
{
    private const int LeaseSeconds = 120;
    private const int MaxAttempts = 6;
    private const string AnalysisUnknown = "openai-outcome-unknown";

    public static IReadOnlyDictionary<string, string> CollectionCooldownRoutes { get; } = new Dictionary<string, string>
    {
        [SenateAffiliationEnrichment.Source] = SenatConnector.Source,
        [AssembleeAffiliationEnrichment.Source] = AssembleeConnector.Source,
        [GroupeSosNewsConnector.Source] = GroupeSosNewsConnector.Source
    };

    public static string ProviderFor(string kind) => CollectionCooldownRoutes.GetValueOrDefault(kind, kind);

    private static bool UsesCollectionCooldown(string provider) =>
        CollectionCooldownRoutes.Values.Contains(provider);

    private const string LockClaimLease = """
        SELECT lease_expires_at,
               (input_revision, documentary_generation) = (@InputRevision, @DocumentaryGeneration) AS current_input
        FROM knowledge.enrichment_request
        WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
        FOR UPDATE
        """;

    public async Task<EnrichmentClaim?> ClaimAsync(string kind, string provider, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var mobility = kind == HatvpMobilityOpinionObservations.Source;
        var documentaryPriority = mobility
            ? "evidence_priority AS MATERIALIZED (SELECT * FROM knowledge.mobility_opinion_documentary_priorities()), "
            : "";
        var priority = mobility
            ? "request.priority::bigint + coalesce((SELECT lead.bonus FROM evidence_priority AS lead WHERE lead.request_key = request.request_key), 0)"
            : "request.priority";
        var budgetReady = mobility ? """
                  OR (request.analysis_budget_wait_usd IS NOT NULL AND (
                      COALESCE((SELECT budget.settled_usd + budget.reserved_usd
                                FROM knowledge.document_analysis_daily_budget AS budget
                                WHERE budget.budget_day = (statement_timestamp() AT TIME ZONE 'Europe/Paris')::date), 0)
                          + request.analysis_budget_wait_usd <= @DailyLimitUsd
                      OR EXISTS (SELECT FROM knowledge.document_analysis_attempt AS analysis
                                 WHERE analysis.reuse_key = request.analysis_budget_wait_key
                                   AND analysis.status IN ('submission_started', 'response_received', 'outcome_unknown')
                                   AND analysis.payload_redacted_at IS NULL)
                  ))
            """ : "";
        // Keep the response correlation while waiting for OpenAI or retrying local processing.
        var awaitingResponse = mobility
            ? "request.outcome = @AnalysisUnknown AND request.continuation IS NOT NULL"
            : "false";
        var responseReady = mobility ? """
            knowledge.document_analysis_response_ready(
                request.kind, request.request_key, request.input_revision, request.documentary_generation, request.continuation)
            """ : "false";
        var resumeResponse = $"""
            (({awaitingResponse}) OR (@Mobility AND request.attempts >= @MaxAttempts AND request.lease_expires_at IS NOT NULL))
              AND {responseReady}
            """;
        var responseDue = mobility ? $"""
                  OR (request.next_attempt_at IS NULL AND {awaitingResponse} AND {responseReady})
            """ : "";
        var expiredAnalysisOutcome = mobility ? """
            CASE WHEN request.attempts >= @MaxAttempts AND request.lease_expires_at IS NOT NULL THEN (
                SELECT CASE WHEN attempt.status = 'permanent_failure' THEN attempt.validation_outcome ELSE @AnalysisUnknown END
                FROM knowledge.document_analysis_attempt AS attempt
                WHERE attempt.id = CASE WHEN pg_input_is_valid(request.continuation, 'uuid') THEN request.continuation::uuid END
                  AND attempt.status IN ('submission_started', 'outcome_unknown', 'permanent_failure')
                  AND attempt.payload_redacted_at IS NULL
                  AND EXISTS (
                      SELECT FROM knowledge.document_analysis_binding AS binding
                      JOIN read_model.prevention_proof AS proof ON proof.id = binding.catalogue_observation_id
                      WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
                        AND (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                            (request.kind, request.request_key, request.input_revision, request.documentary_generation)
                  )
            ) END
            """ : "NULL::text";
        return await connection.QuerySingleOrDefaultAsync<EnrichmentClaim>(new CommandDefinition($"""
            WITH {documentaryPriority}candidate AS (
                SELECT request.kind, request.request_key, ({resumeResponse}) IS TRUE AS resume_response,
                       ({awaitingResponse}) IS TRUE AS awaiting_response, {expiredAnalysisOutcome} AS expired_analysis_outcome
                FROM knowledge.enrichment_request AS request
                WHERE request.kind = @Kind AND (request.next_attempt_at <= statement_timestamp()
                  {budgetReady} {responseDue})
                  AND (request.lease_expires_at IS NULL OR request.lease_expires_at <= statement_timestamp())
                  AND NOT EXISTS (
                      SELECT 1 FROM knowledge.enrichment_provider_cooldown
                      WHERE provider = @Provider AND blocked_until > statement_timestamp())
                  AND (NOT @UseCollectionCooldown OR NOT EXISTS (
                      SELECT FROM ingestion.collection_provider
                      WHERE provider = @Provider AND blocked_until > statement_timestamp()))
                ORDER BY {priority} DESC, request.next_attempt_at, request.request_key
                LIMIT 1
                FOR UPDATE OF request SKIP LOCKED
            ), claimed AS (
                UPDATE knowledge.enrichment_request AS request
                SET lease_token = CASE WHEN candidate.resume_response OR (attempts < @MaxAttempts AND NOT candidate.awaiting_response)
                        THEN @LeaseToken END,
                    lease_expires_at = CASE WHEN candidate.resume_response OR (attempts < @MaxAttempts AND NOT candidate.awaiting_response)
                        THEN statement_timestamp() + @LeaseSeconds * interval '1 second' END,
                    next_attempt_at = CASE WHEN candidate.resume_response THEN statement_timestamp()
                        WHEN attempts < @MaxAttempts AND NOT candidate.awaiting_response THEN next_attempt_at END,
                    outcome = CASE WHEN candidate.resume_response THEN @AnalysisUnknown
                        WHEN attempts >= @MaxAttempts OR candidate.awaiting_response
                            THEN COALESCE(candidate.expired_analysis_outcome, 'lease_expired') ELSE outcome END,
                    continuation = CASE WHEN candidate.resume_response OR candidate.expired_analysis_outcome = @AnalysisUnknown
                        OR (NOT @Mobility AND attempts < @MaxAttempts) THEN continuation END,
                    attempts = CASE WHEN candidate.resume_response AND (NOT candidate.awaiting_response OR next_attempt_at IS NULL)
                        THEN 1 ELSE LEAST(attempts + 1, @MaxAttempts) END,
                    analysis_budget_wait_usd = NULL,
                    analysis_budget_wait_key = NULL
                FROM candidate
                WHERE (request.kind, request.request_key) = (candidate.kind, candidate.request_key)
                RETURNING request.kind, request.request_key, request.input_revision, request.attempts, request.lease_token,
                          request.documentary_generation, request.continuation, request.admission_event_id, candidate.resume_response
            )
            SELECT kind AS "Kind", request_key AS "RequestKey", input_revision AS "InputRevision",
                attempts AS "Attempts", lease_token AS "LeaseToken", CAST(@Provider AS text) AS "Provider",
                documentary_generation AS "DocumentaryGeneration", continuation AS "Continuation", admission_event_id AS "AdmissionEventId",
                resume_response AS "ResumeResponse"
            FROM claimed WHERE lease_token IS NOT NULL
            """, new
        {
            Kind = kind, Provider = provider, Mobility = mobility, UseCollectionCooldown = UsesCollectionCooldown(provider),
            DocumentAnalysisStore.DailyLimitUsd, AnalysisUnknown,
            LeaseToken = Guid.NewGuid(), LeaseSeconds, MaxAttempts
        },
            cancellationToken: cancellationToken));
    }

    public static Task<bool> LockCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EnrichmentClaim claim, CancellationToken cancellationToken) => connection.QuerySingleAsync<bool>(new CommandDefinition($"""
        WITH locked AS MATERIALIZED ({LockClaimLease})
        SELECT COALESCE((SELECT current_input AND lease_expires_at > clock_timestamp() FROM locked), false)
        """, new { claim.Kind, claim.RequestKey, claim.LeaseToken, claim.InputRevision, claim.DocumentaryGeneration },
        transaction, cancellationToken: cancellationToken));

    public async Task<bool> FinishAsync(EnrichmentClaim claim, string outcome, CancellationToken cancellationToken,
        DateTimeOffset? nextAttemptAt = null, bool retryable = false, TimeSpan? providerRetryAfter = null,
        string? continuation = null)
    {
        var retrySeconds = retryable ? Math.Min(900, 60 * (1 << (claim.Attempts - 1))) : 0;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition($"""
            WITH locked AS MATERIALIZED ({LockClaimLease}), settled AS (
                UPDATE knowledge.enrichment_request
                SET outcome = CASE
                        WHEN locked.current_input AND @ResumeResponse AND @Retryable AND attempts < @MaxAttempts THEN @AnalysisUnknown
                        WHEN locked.current_input THEN @Outcome
                    END,
                    next_attempt_at = CASE
                        WHEN NOT locked.current_input THEN statement_timestamp()
                        WHEN NOT @Retryable THEN @NextAttemptAt
                        WHEN attempts < @MaxAttempts THEN GREATEST(@NextAttemptAt,
                            statement_timestamp() + @RetrySeconds * interval '1 second',
                            statement_timestamp() + @ProviderRetrySeconds * interval '1 second')
                    END,
                    attempts = CASE WHEN NOT locked.current_input OR (NOT @Retryable AND @NextAttemptAt IS NOT NULL)
                                    THEN 0 ELSE attempts END,
                    continuation = CASE
                        WHEN NOT locked.current_input THEN NULL
                        WHEN @ResumeResponse AND @Retryable AND attempts < @MaxAttempts THEN continuation
                        WHEN @Retryable AND attempts < @MaxAttempts THEN COALESCE(@Continuation, continuation)
                        WHEN NOT @Retryable AND (@NextAttemptAt IS NOT NULL OR @Outcome = @AnalysisUnknown) THEN @Continuation
                    END,
                    lease_token = NULL,
                    lease_expires_at = NULL
                FROM locked
                WHERE kind = @Kind AND request_key = @RequestKey
                  AND locked.lease_expires_at > clock_timestamp()
                RETURNING locked.current_input
            ), cooldown AS (
                INSERT INTO knowledge.enrichment_provider_cooldown AS provider (provider, blocked_until)
                SELECT @Provider, statement_timestamp() + @ProviderRetrySeconds * interval '1 second'
                WHERE @ProviderRetrySeconds IS NOT NULL AND NOT @UseCollectionCooldown
                ON CONFLICT (provider) DO UPDATE
                SET blocked_until = GREATEST(provider.blocked_until, EXCLUDED.blocked_until)
            ), collection_cooldown AS (
                INSERT INTO ingestion.collection_provider AS provider (provider, blocked_until)
                SELECT @Provider, statement_timestamp() + @ProviderRetrySeconds * interval '1 second'
                WHERE @ProviderRetrySeconds IS NOT NULL AND @UseCollectionCooldown
                ON CONFLICT (provider) DO UPDATE
                SET blocked_until = GREATEST(provider.blocked_until, EXCLUDED.blocked_until)
            )
            SELECT COALESCE((SELECT current_input FROM settled), false)
            """, new
            {
                claim.Kind, claim.RequestKey, claim.InputRevision, claim.LeaseToken, claim.DocumentaryGeneration, claim.ResumeResponse,
                claim.Provider, MaxAttempts, UseCollectionCooldown = UsesCollectionCooldown(claim.Provider),
                Outcome = outcome, AnalysisUnknown, NextAttemptAt = nextAttemptAt?.ToUniversalTime(), Retryable = retryable,
                RetrySeconds = retrySeconds, ProviderRetrySeconds = providerRetryAfter?.TotalSeconds,
                Continuation = continuation
            }, cancellationToken: cancellationToken));
    }
}

internal sealed record EnrichmentClaim(string Kind, string RequestKey, long InputRevision, int Attempts, Guid LeaseToken,
    string Provider, long DocumentaryGeneration, string? Continuation = null, Guid? AdmissionEventId = null,
    bool ResumeResponse = false)
{
    public EnrichmentExecution Execution { get; init; }

    public override string ToString() => $"{nameof(EnrichmentClaim)} {{ Kind = {Kind}, Attempts = {Attempts} }}";
}
