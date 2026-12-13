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
        [GroupeSosNewsConnector.Source] = GroupeSosNewsConnector.Source,
        [HatvpDeclarationAnalysis.Source] = HatvpConnector.Source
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

    // Older workers did not write continuation. Only the exact origin lease can supply that missing link.
    private const string CorrelatedAnalysis = """
        SELECT attempt.id, attempt.status, attempt.validation_outcome
        FROM knowledge.document_analysis_binding AS binding
        JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
        WHERE @DocumentAnalysis AND (request.continuation IS NOT NULL OR request.lease_token IS NOT NULL)
          AND (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
              (request.kind, request.request_key, request.input_revision, request.documentary_generation)
          AND (binding.input_document_id = request.input_revision OR binding.kind = 'bodacc' OR EXISTS (
              SELECT FROM read_model.prevention_proof AS proof WHERE proof.id = binding.catalogue_observation_id))
          AND binding.withdrawn_at IS NULL AND attempt.payload_redacted_at IS NULL
          AND CASE WHEN request.continuation IS NOT NULL THEN attempt.id::text = request.continuation
                   ELSE (attempt.origin_kind, attempt.origin_request_key, attempt.origin_lease_token) =
                        (request.kind, request.request_key, request.lease_token)
              END
        ORDER BY attempt.submitted_at DESC, attempt.id
        LIMIT 1
        """;

    private const string CorrelatedConceptDecision = """
        SELECT attempt.id, attempt.status, attempt.validation_outcome
        FROM knowledge.document_analysis_attempt AS attempt
        WHERE attempt.reuse_key = request.request_key
          AND attempt.origin_kind = request.kind AND attempt.origin_request_key = request.request_key
          AND (attempt.id::text = request.continuation OR attempt.origin_lease_token = request.lease_token)
        ORDER BY attempt.submitted_at DESC, attempt.id
        LIMIT 1
        """;

    public async Task<EnrichmentClaim?> ClaimAsync(string kind, string provider, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var mobility = kind == HatvpMobilityOpinionObservations.Source;
        var documentAnalysis = DocumentAnalysisStore.IsDocumentAnalysis(kind);
        var conceptDecision = kind == ConceptDecisionStore.Kind;
        var openAi = documentAnalysis || conceptDecision;
        var correlatedAnalysis = conceptDecision ? CorrelatedConceptDecision : CorrelatedAnalysis;
        var documentaryPriority = mobility
            ? "evidence_priority AS MATERIALIZED (SELECT * FROM knowledge.mobility_opinion_documentary_priorities()), "
            : "";
        var priority = mobility
            ? "request.priority::bigint + coalesce((SELECT lead.bonus FROM evidence_priority AS lead WHERE lead.request_key = request.request_key), 0)"
            : "request.priority";
        var budgetReady = openAi ? """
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
        const string awaitingResponse = """
            (@OpenAi AND request.outcome IN (@AnalysisUnknown, @BatchPendingOutcome) AND request.continuation IS NOT NULL) IS TRUE
            """;
        var responseDue = openAi ? $"""
                  OR (request.next_attempt_at IS NULL AND {awaitingResponse}
                      AND analysis.status IN ('response_received', 'permanent_failure', 'retryable_failure'))
            """ : "";
        return await connection.QuerySingleOrDefaultAsync<EnrichmentClaim>(new CommandDefinition($"""
            WITH {documentaryPriority}candidate AS (
                SELECT request.kind, request.request_key, analysis.id AS analysis_id,
                       (analysis.status = 'response_received') IS TRUE AS resume_response,
                       {awaitingResponse} AS awaiting_response,
                       CASE WHEN analysis.status IN ('submission_started', 'outcome_unknown', 'response_received') THEN @AnalysisUnknown
                            WHEN analysis.status IN ('permanent_failure', 'retryable_failure') THEN analysis.validation_outcome
                       END AS analysis_outcome,
                       request.attempts < @MaxAttempts AND (analysis.status = 'retryable_failure'
                           OR (analysis.status IS NULL AND NOT ({awaitingResponse}))) IS TRUE AS claim_normally
                FROM knowledge.enrichment_request AS request
                LEFT JOIN LATERAL ({correlatedAnalysis}) AS analysis ON true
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
                SET lease_token = CASE WHEN candidate.resume_response OR candidate.claim_normally THEN @LeaseToken END,
                    lease_expires_at = CASE WHEN candidate.resume_response OR candidate.claim_normally
                        THEN statement_timestamp() + @LeaseSeconds * interval '1 second' END,
                    next_attempt_at = CASE WHEN candidate.resume_response THEN statement_timestamp()
                        WHEN candidate.claim_normally THEN LEAST(next_attempt_at, statement_timestamp()) END,
                    outcome = CASE WHEN candidate.claim_normally THEN CASE WHEN NOT candidate.awaiting_response THEN outcome END
                        ELSE COALESCE(candidate.analysis_outcome, 'lease_expired') END,
                    continuation = CASE WHEN candidate.analysis_outcome = @AnalysisUnknown THEN candidate.analysis_id::text
                        WHEN NOT @OpenAi AND candidate.claim_normally THEN continuation END,
                    attempts = CASE
                        WHEN candidate.resume_response AND (NOT candidate.awaiting_response OR next_attempt_at IS NULL) THEN 1
                        WHEN candidate.resume_response OR candidate.claim_normally THEN LEAST(attempts + 1, @MaxAttempts)
                        ELSE attempts
                    END,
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
            Kind = kind, Provider = provider, DocumentAnalysis = documentAnalysis, OpenAi = openAi,
            UseCollectionCooldown = UsesCollectionCooldown(provider),
            OpenAiBudget.DailyLimitUsd, AnalysisUnknown, DocumentAnalysisStore.BatchPendingOutcome,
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
        var documentAnalysis = DocumentAnalysisStore.IsDocumentAnalysis(claim.Kind);
        var conceptDecision = claim.Kind == ConceptDecisionStore.Kind;
        var correlatedAnalysis = conceptDecision ? CorrelatedConceptDecision : CorrelatedAnalysis;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition($"""
            WITH locked AS MATERIALIZED ({LockClaimLease}), finishing AS (
                SELECT locked.current_input, locked.lease_expires_at, analysis.id AS analysis_id,
                       (@Retryable AND analysis.status = 'response_received'
                           AND (NOT @ResumeResponse OR request.attempts < @MaxAttempts)) IS TRUE AS retry_response,
                       (@Retryable AND analysis.status IN ('submission_started', 'outcome_unknown')
                           OR @AwaitAnalysis AND analysis.status IN ('submission_started', 'outcome_unknown', 'response_received'))
                           IS TRUE AS await_response,
                       CASE WHEN (@Retryable OR @AwaitAnalysis) AND analysis.status = 'permanent_failure'
                            THEN analysis.validation_outcome END AS refusal
                FROM locked
                JOIN knowledge.enrichment_request AS request
                    ON (request.kind, request.request_key) = (@Kind, @RequestKey)
                LEFT JOIN LATERAL ({correlatedAnalysis}) AS analysis ON locked.current_input
            ), settled AS (
                UPDATE knowledge.enrichment_request AS request
                SET outcome = CASE
                        WHEN NOT finishing.current_input THEN NULL
                        WHEN finishing.retry_response OR finishing.await_response THEN @AnalysisUnknown
                        ELSE COALESCE(finishing.refusal, @Outcome)
                    END,
                    next_attempt_at = CASE
                        WHEN NOT finishing.current_input THEN statement_timestamp()
                        WHEN finishing.retry_response THEN GREATEST(@NextAttemptAt, statement_timestamp() +
                            (CASE WHEN @ResumeResponse THEN @RetrySeconds ELSE 60 END) * interval '1 second',
                            statement_timestamp() + @ProviderRetrySeconds * interval '1 second')
                        WHEN finishing.await_response OR finishing.refusal IS NOT NULL THEN NULL
                        WHEN NOT @Retryable THEN @NextAttemptAt
                        WHEN NOT @ResumeResponse AND attempts < @MaxAttempts THEN GREATEST(@NextAttemptAt,
                            statement_timestamp() + @RetrySeconds * interval '1 second',
                            statement_timestamp() + @ProviderRetrySeconds * interval '1 second')
                    END,
                    attempts = CASE WHEN NOT finishing.current_input OR (NOT @Retryable AND @NextAttemptAt IS NOT NULL)
                        OR (finishing.retry_response AND NOT @ResumeResponse) THEN 0 ELSE attempts END,
                    continuation = CASE
                        WHEN NOT finishing.current_input THEN NULL
                        WHEN finishing.retry_response OR finishing.await_response THEN finishing.analysis_id::text
                        WHEN finishing.refusal IS NOT NULL THEN NULL
                        WHEN @Retryable AND NOT @ResumeResponse AND attempts < @MaxAttempts THEN COALESCE(@Continuation,
                            CASE WHEN NOT @OpenAi THEN continuation END)
                        WHEN NOT @Retryable AND (@NextAttemptAt IS NOT NULL OR @Outcome = @AnalysisUnknown) THEN @Continuation
                    END,
                    lease_token = NULL,
                    lease_expires_at = NULL
                FROM finishing
                WHERE request.kind = @Kind AND request.request_key = @RequestKey
                  AND finishing.lease_expires_at > clock_timestamp()
                RETURNING finishing.current_input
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
                DocumentAnalysis = documentAnalysis, OpenAi = documentAnalysis || conceptDecision,
                AwaitAnalysis = outcome is AnalysisUnknown or "openai-in-progress",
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
