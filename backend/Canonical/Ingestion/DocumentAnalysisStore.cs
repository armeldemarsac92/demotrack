using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal enum DocumentAnalysisStartKind
{
    Submit, Reuse, BatchPending, Unknown, NoProviderAccess, BudgetDeferred, TooExpensive, Withdrawn, Superseded
}

internal sealed record DocumentAnalysisInput(
    string ReuseKey, string Model, string ContractVersion, string PromptVersion, string SchemaVersion,
    DocumentApproval? Approval = null, Guid? RawAttemptId = null, string? RawFactsSha256 = null,
    IAnalysisBinding? Binding = null);

internal interface IAnalysisBinding
{
    // Local evidence identifiers distinguish revocable bindings, never paid content.
    long[] ObservationIds => [];

    Task<bool> IsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        CancellationToken token);

    Task<bool> BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim, Guid attemptId,
        CancellationToken token);
}

internal sealed record DocumentAnalysisAttempt(Guid Id, string Status, string? RequestJson, string? ResponseJson,
    string? FailureOutcome, string ContractVersion)
{
    public override string ToString() => $"{nameof(DocumentAnalysisAttempt)} {{ Id = {Id} }}";
}

internal sealed record DocumentAnalysisStart(DocumentAnalysisStartKind Kind, DocumentAnalysisAttempt? Attempt = null);

internal sealed class DocumentAnalysisStore(NpgsqlDataSource dataSource)
{
    public async Task<DocumentAnalysisStart> BeginAsync(EnrichmentClaim claim, DocumentAnalysisInput input,
        OpenAiRequest? request, CancellationToken token, string[]? preferredRequests = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, transaction, cancellationToken: token);

        // Independent queue entries can have the same compatible analysis.
        await connection.ExecuteAsync(Command(
            "SELECT pg_advisory_xact_lock(hashtextextended('document-analysis:' || @ReuseKey, 0))", new { input.ReuseKey }));
        if (input.Binding is { } binding && !await binding.IsAvailableAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Withdrawn);

        if (input.Approval is { } approval)
        {
            // Serialize the final permission check with withdrawal, including the first binding.
            await connection.ExecuteAsync(Command("""
                SELECT key FROM ingestion.source WHERE key =
                    (SELECT source FROM ingestion.document WHERE id = @DocumentId) FOR NO KEY UPDATE
                """, approval));
            if (claim.InputRevision != approval.DocumentId ||
                !await connection.ExecuteScalarAsync<bool>(Command("""
                    SELECT EXISTS (SELECT FROM ingestion.available_document_reading
                        WHERE (id, sha256, input_sha256) = (@DocumentId, @Sha256, @InputSha256))
                    """, approval)))
                return new(DocumentAnalysisStartKind.Withdrawn);
            if (input.RawAttemptId is { } raw && !await connection.ExecuteScalarAsync<bool>(Command("""
                    SELECT EXISTS (SELECT FROM knowledge.document_raw_facts
                        WHERE (input_document_id, id, facts_sha256) = (@DocumentId, @raw, @RawFactsSha256))
                    """, new { approval.DocumentId, raw, input.RawFactsSha256 })))
                return new(DocumentAnalysisStartKind.Superseded);
        }
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        // bind_document_reading also locks an existing binding on conflict. Take it before
        // the shared attempt, in the same order as reconversion and withdrawal.
        if (input.Approval is { } edition)
            await connection.ExecuteAsync(Command("""
                SELECT 1 FROM knowledge.document_analysis_binding
                WHERE input_document_id = @DocumentId AND request_key = 'reading:' || @RequestKey
                ORDER BY attempt_id FOR UPDATE
                """, new { edition.DocumentId, claim.RequestKey }));

        // A refusal only applies to the exact paid request. A compatible response survives a change of envelope.
        var requestSha256 = request?.ComputeSha256();
        var attempt = await connection.QuerySingleOrDefaultAsync<DocumentAnalysisAttempt>(Command("""
            SELECT id, status, request_json AS "RequestJson", response_json AS "ResponseJson",
                   CASE WHEN status = 'permanent_failure' THEN validation_outcome END AS "FailureOutcome",
                   contract_version AS "ContractVersion"
            FROM knowledge.document_analysis_attempt
            WHERE reuse_key = @ReuseKey
              AND (status IN ('submission_started', 'outcome_unknown')
                OR (status = 'response_received' AND (payload_redacted_at IS NULL OR origin_kind <> 'document-facts'))
                OR (status = 'permanent_failure' AND request_sha256 = @requestSha256))
            ORDER BY status = 'permanent_failure'
            LIMIT 1 FOR UPDATE
            """, new { input.ReuseKey, requestSha256 }));
        if (claim.Continuation is not null && claim.Continuation != attempt?.Id.ToString())
            return new(DocumentAnalysisStartKind.Superseded);

        DocumentAnalysisStartKind kind;
        if (attempt is not null)
        {
            if (attempt.RequestJson is null)
                return new(attempt.Status is "submission_started" or "outcome_unknown"
                    ? DocumentAnalysisStartKind.Unknown : DocumentAnalysisStartKind.Withdrawn);

            kind = attempt.Status is "response_received" or "permanent_failure"
                ? DocumentAnalysisStartKind.Reuse : DocumentAnalysisStartKind.Unknown;
        }
        else
        {
            if (request is null)
                return new(DocumentAnalysisStartKind.NoProviderAccess);
            if (request.MaximumCostUsd > OpenAiBudget.DailyLimitUsd)
                return new(DocumentAnalysisStartKind.TooExpensive);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaximumCostUsd);

            var (budgetDay, reservedAt, reserved) =
                await OpenAiBudget.ReserveAsync(connection, transaction, request.MaximumCostUsd, token,
                    request.BatchDestination is null ? null : claim, preferredRequests);
            if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
                return new(DocumentAnalysisStartKind.Superseded);
            if (!reserved)
            {
                await connection.ExecuteAsync(Command("""
                    UPDATE knowledge.enrichment_request
                    SET outcome = @DeferredOutcome,
                        next_attempt_at = (@budgetDay::date + 1)::timestamp AT TIME ZONE 'Europe/Paris',
                        attempts = GREATEST(0, attempts - 1), lease_token = NULL, lease_expires_at = NULL,
                        analysis_budget_wait_usd = @MaximumCostUsd, analysis_budget_wait_key = @ReuseKey
                    WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
                    """, new
                {
                    OpenAiBudget.DeferredOutcome,
                    budgetDay,
                    request.MaximumCostUsd,
                    input.ReuseKey,
                    claim.Kind,
                    claim.RequestKey,
                    claim.LeaseToken
                }));
                await transaction.CommitAsync(token);
                return new(DocumentAnalysisStartKind.BudgetDeferred);
            }

            var attemptId = Guid.NewGuid();
            await connection.ExecuteAsync(Command("""
                INSERT INTO knowledge.document_analysis_attempt (id, reuse_key, model, contract_version, prompt_version,
                    schema_version, pricing_version, request_sha256, request_json, origin_kind, origin_request_key,
                    origin_lease_token, budget_day, reserved_cost_usd, status, submitted_at, raw_attempt_id, raw_facts_sha256,
                    batch_project_id)
                VALUES (@attemptId, @ReuseKey, @Model, @ContractVersion, @PromptVersion, @SchemaVersion, @PricingVersion,
                    @requestSha256, @Json, @Kind, @RequestKey, @LeaseToken, @budgetDay::date,
                    @MaximumCostUsd, 'submission_started', @reservedAt, @RawAttemptId, @RawFactsSha256, @BatchDestination)
                """, new
            {
                attemptId,
                input.ReuseKey,
                input.Model,
                input.ContractVersion,
                input.PromptVersion,
                input.SchemaVersion,
                input.RawAttemptId,
                input.RawFactsSha256,
                request.PricingVersion,
                request.BatchDestination,
                requestSha256,
                request.Json,
                claim.Kind,
                claim.RequestKey,
                claim.LeaseToken,
                budgetDay,
                reservedAt,
                request.MaximumCostUsd
            }));
            kind = request.BatchDestination is null ? DocumentAnalysisStartKind.Submit : DocumentAnalysisStartKind.BatchPending;
            attempt = new(attemptId, "submission_started", request.Json, null, null, input.ContractVersion);
        }

        if (input.Approval is { } document && !await connection.ExecuteScalarAsync<bool>(Command("""
            SELECT knowledge.bind_document_reading(@Id, @DocumentId, @RequestKey)
            """, new { attempt.Id, document.DocumentId, claim.RequestKey })))
            return new(DocumentAnalysisStartKind.Withdrawn);

        if (input.Binding is not null && !await input.Binding.BindAsync(connection, transaction, claim, attempt.Id, token))
            return new(DocumentAnalysisStartKind.Withdrawn);

        await connection.ExecuteAsync(Command("""
            UPDATE knowledge.enrichment_request
            SET continuation = @Id::text,
                lease_token = CASE WHEN NOT @waiting THEN lease_token END,
                lease_expires_at = CASE WHEN NOT @waiting THEN lease_expires_at END,
                outcome = @outcome
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new
        {
            attempt.Id,
            claim.Kind,
            claim.RequestKey,
            claim.LeaseToken,
            waiting = kind is DocumentAnalysisStartKind.Unknown or DocumentAnalysisStartKind.BatchPending,
            outcome = kind switch
            {
                DocumentAnalysisStartKind.BatchPending => "openai-batch",
                DocumentAnalysisStartKind.Unknown => "openai-outcome-unknown",
                _ => (string?)null
            }
        }));
        await transaction.CommitAsync(token);
        return new(kind, attempt);
    }

    // Only for a refusal known to precede execution. Ambiguous submissions keep their entire reservation.
    public async Task RejectAsync(EnrichmentClaim claim, Guid id, string outcome, DateTimeOffset? retryAt, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        await ReleaseAsync(db, [id], outcome, retryAt.HasValue, token, transaction, claim.LeaseToken);
        await EnrichmentQueue.FinishAsync(db, transaction, claim, outcome, retryAt, retryAt.HasValue, token);
        await transaction.CommitAsync(token);
    }

    internal static async Task ReleaseAsync(NpgsqlConnection db, Guid[] ids, string outcome, bool retry, CancellationToken token,
        NpgsqlTransaction? transaction = null, Guid? lease = null, DateTimeOffset? retryAt = null)
    {
        var batch = lease is null;
        await using var batchTransaction = batch && transaction is null
            ? await db.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, token) : null;
        var currentTransaction = transaction ?? batchTransaction;
        if (batch)
        {
            // BeginAsync holds the attempt lock until its continuation is visible. Take the lock before looking for linked requests.
            await db.ExecuteAsync(new CommandDefinition("""
                SELECT id FROM knowledge.document_analysis_attempt
                WHERE id = ANY(@ids) AND status IN ('submission_started', 'outcome_unknown') AND batch_project_id IS NOT NULL
                ORDER BY id FOR NO KEY UPDATE
                """, new { ids }, currentTransaction, cancellationToken: token));
        }

        await db.ExecuteAsync(new CommandDefinition($"""
            WITH {EnrichmentQueue.Cooldown}, failed AS (
                UPDATE knowledge.document_analysis_attempt
                SET status = @status, settled_cost_usd = 0, validation_outcome = @outcome,
                    validated_at = clock_timestamp(), updated_at = clock_timestamp()
                WHERE id = ANY(@ids) AND (status = 'submission_started' AND origin_lease_token = @lease::uuid
                    OR @batch AND batch_project_id IS NOT NULL AND status IN ('submission_started', 'outcome_unknown'))
                RETURNING id, budget_day, reserved_cost_usd, payload_redacted_at
            ), released_requests AS (
                UPDATE knowledge.enrichment_request AS request
                SET continuation = NULL, outcome = @outcome,
                    attempts = CASE WHEN @refundAttempt THEN GREATEST(0, request.attempts - 1)
                        WHEN @retry AND request.attempts >= @MaxAttempts THEN 0 ELSE request.attempts END,
                    next_attempt_at = CASE WHEN @retry THEN GREATEST(request.next_attempt_at,
                        COALESCE(@retryAt::timestamptz, statement_timestamp()),
                        CASE WHEN NOT @refundAttempt AND request.attempts >= @MaxAttempts
                             THEN (failed.budget_day + 1)::timestamp AT TIME ZONE 'Europe/Paris' END) END
                FROM failed
                WHERE @batch
                  AND failed.payload_redacted_at IS NULL AND request.kind = @Kind
                  AND request.lease_token IS NULL AND request.continuation = failed.id::text
                  AND EXISTS (
                      SELECT FROM knowledge.document_analysis_binding AS binding
                      JOIN ingestion.available_document_reading AS reading ON reading.id = binding.input_document_id
                      WHERE binding.attempt_id = failed.id AND binding.input_document_id = request.input_revision
                        AND binding.request_key = 'reading:' || request.request_key AND binding.withdrawn_at IS NULL
                  )
            ), totals AS (
                SELECT budget_day, sum(reserved_cost_usd) AS cost FROM failed GROUP BY budget_day
            )
            UPDATE knowledge.document_analysis_daily_budget AS budget
            SET reserved_usd = budget.reserved_usd - totals.cost
            FROM totals WHERE budget.budget_day = totals.budget_day
            """, new
        {
            ids,
            outcome,
            lease,
            batch,
            retry,
            DocumentExtraction.Kind,
            BlockedUntil = batch && outcome == "rate-limited" ? retryAt?.ToUniversalTime() : null,
            EnrichmentQueue.MaxAttempts,
            // A timed provider refusal counts toward the queue's ordinary retry limit.
            refundAttempt = retry && retryAt is null,
            retryAt = retryAt?.ToUniversalTime(),
            status = retry ? "retryable_failure" : "permanent_failure"
        }, currentTransaction, cancellationToken: token));
        if (batchTransaction is not null)
            await batchTransaction.CommitAsync(token);
    }

    public async Task RecordResponseAsync(Guid attemptId, string responseJson, string? remoteId, string? usageJson,
        decimal? costUsd, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            WITH received AS (
                UPDATE knowledge.document_analysis_attempt
                SET status = 'response_received',
                    response_json = CASE WHEN payload_redacted_at IS NULL THEN @responseJson END,
                    remote_id = COALESCE(remote_id, @remoteId),
                    usage_json = COALESCE(usage_json, @usageJson::jsonb), settled_cost_usd = @costUsd,
                    updated_at = clock_timestamp()
                WHERE id = @attemptId AND (status IN ('submission_started', 'outcome_unknown') OR
                    (status = 'response_received' AND (response_json = @responseJson OR payload_redacted_at IS NOT NULL)
                     AND settled_cost_usd IS NULL AND @costUsd::numeric IS NOT NULL))
                RETURNING budget_day, reserved_cost_usd, settled_cost_usd
            )
            UPDATE knowledge.document_analysis_daily_budget AS budget
            SET reserved_usd = budget.reserved_usd - received.reserved_cost_usd,
                settled_usd = budget.settled_usd + received.settled_cost_usd
            FROM received WHERE budget.budget_day = received.budget_day AND received.settled_cost_usd IS NOT NULL
            """, new { attemptId, responseJson, remoteId, usageJson, costUsd }, cancellationToken: token));
    }
}
