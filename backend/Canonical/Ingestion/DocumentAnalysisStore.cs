using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal enum DocumentAnalysisStartKind
{
    Submit,
    Reuse,
    InProgress,
    Unknown,
    NoProviderAccess,
    BudgetDeferred,
    TooExpensive,
    InputTooLarge,
    Withdrawn,
    Superseded,
    RecoveryInputChanged
}

internal sealed record DocumentAnalysisInput(string ReuseKey, string Model, string ContractVersion, string PromptVersion,
    string SchemaVersion, long CatalogueObservationId, DateOnly OpinionOn, string ReferenceUrl, string DocumentSha256,
    string DocumentVersion, bool MaySubmit = true, IReadOnlyList<string>? RecoveryReuseKeys = null)
{
    public override string ToString() => $"{nameof(DocumentAnalysisInput)} {{ Model = {Model}, ContractVersion = {ContractVersion} }}";
}

internal sealed record DocumentAnalysisAttempt(Guid Id, string RequestJson, string? ResponseJson, string? FailureOutcome,
    string ContractVersion)
{
    public override string ToString() => $"{nameof(DocumentAnalysisAttempt)} {{ Id = {Id} }}";
}

internal sealed record DocumentAnalysisStart(DocumentAnalysisStartKind Kind, DocumentAnalysisAttempt? Attempt = null);

internal sealed class DocumentAnalysisStore(NpgsqlDataSource dataSource)
{
    public const string BudgetDeferredOutcome = OpenAiBudget.DeferredOutcome;

    public async Task<DocumentAnalysisStart> BeginAsync(EnrichmentClaim claim, DocumentAnalysisInput input,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<MobilityResponsesRequest?>> prepareRequest,
        CancellationToken token)
    {
        if (claim.Kind != HatvpMobilityOpinionObservations.Source ||
            string.IsNullOrEmpty(input.DocumentSha256) || string.IsNullOrEmpty(input.DocumentVersion))
            throw new ArgumentException("La soumission documentaire ne correspond pas au contrat de stockage.", nameof(input));

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        Task<int> ExecuteAsync(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args,
            transaction, cancellationToken: token));

        var binding = new
        {
            claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
            input.CatalogueObservationId, input.DocumentSha256, input.DocumentVersion
        };

        // Respect the same source -> request lock order as SnapshotStore.
        await ExecuteAsync("""
            SELECT revision FROM ingestion.source WHERE key IN (@Catalogue, @Kind) ORDER BY key FOR SHARE
            """, new { Catalogue = EthicsConnector.Source, claim.Kind });
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        // Distinct catalogue requests can select the same analysis. The database index also enforces that selection.
        await ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('document-analysis:' || @ReuseKey, 0))", input);
        Guid? recoveryAttempt = claim.ResumeResponse && Guid.TryParse(claim.Continuation, out var attemptIdToResume)
            ? attemptIdToResume : null;
        var eligibility = await connection.QuerySingleAsync<AnalysisEligibility>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM read_model.prevention_proof AS proof
                JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
                WHERE proof.id = @CatalogueObservationId AND proof.external_id = @RequestKey
                  AND opinion.reference_url = @ReferenceUrl AND opinion.opinion_on = @OpinionOn::date
            ) AS "CatalogueCurrent", knowledge.hatvp_analysis_withdrawn(
                @CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256, @recoveryAttempt) AS "Withdrawn"
            """, new
        {
            claim.RequestKey, input.CatalogueObservationId, input.ReferenceUrl, input.DocumentVersion, input.DocumentSha256, recoveryAttempt,
            OpinionOn = FormattableString.Invariant($"{input.OpinionOn:yyyy-MM-dd}")
        }, transaction, cancellationToken: token));
        if (eligibility.Withdrawn)
            return new(DocumentAnalysisStartKind.Withdrawn);
        if (!eligibility.CatalogueCurrent)
            return new(DocumentAnalysisStartKind.Superseded);

        Task BindAsync(Guid attemptId) => ExecuteAsync("""
            WITH binding AS (
                INSERT INTO knowledge.document_analysis_binding (attempt_id, catalogue_observation_id, kind, request_key,
                    input_revision, documentary_generation, document_sha256, document_version)
                VALUES (@attemptId, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                    @DocumentSha256, @DocumentVersion)
                ON CONFLICT DO NOTHING
            )
            UPDATE knowledge.enrichment_request SET continuation = @attemptId::text
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new { attemptId, claim.LeaseToken, binding.CatalogueObservationId, binding.Kind, binding.RequestKey,
                binding.InputRevision, binding.DocumentaryGeneration, binding.DocumentSha256, binding.DocumentVersion });

        string[] reuseKeys = claim.ResumeResponse && input.RecoveryReuseKeys is { } historical
            ? [input.ReuseKey, ..historical] : [input.ReuseKey];
        Task<SelectedAttempt?> SelectAsync(string? expectedRequestSha256) =>
            connection.QuerySingleOrDefaultAsync<SelectedAttempt>(new CommandDefinition("""
            SELECT attempt.id, attempt.request_json AS "RequestJson", attempt.response_json AS "ResponseJson",
                   CASE WHEN attempt.status = 'permanent_failure' THEN attempt.validation_outcome END AS "FailureOutcome",
                   attempt.status, attempt.contract_version AS "ContractVersion",
                   knowledge.hatvp_analysis_withdrawn(@CatalogueObservationId, @RequestKey, @DocumentVersion,
                       @DocumentSha256, attempt.id) AS "Withdrawn",
                   EXISTS (
                       SELECT FROM knowledge.enrichment_request AS origin
                       WHERE (origin.kind, origin.request_key, origin.lease_token) =
                           (attempt.origin_kind, attempt.origin_request_key, attempt.origin_lease_token)
                         AND origin.lease_expires_at > clock_timestamp()
                   ) AS "OriginLeaseCurrent"
            FROM knowledge.document_analysis_attempt AS attempt
            WHERE attempt.reuse_key = ANY(@reuseKeys) AND (
                (@expectedRequestSha256 IS NULL AND attempt.status IN ('submission_started', 'outcome_unknown', 'response_received')) OR
                (attempt.status = 'permanent_failure' AND attempt.request_sha256 = @expectedRequestSha256))
              AND (NOT @ResumeResponse OR (
                  attempt.id = @recoveryAttempt AND attempt.status = 'response_received'
                  AND EXISTS (
                      SELECT FROM knowledge.document_analysis_binding AS binding
                      WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
                        AND (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation,
                             binding.catalogue_observation_id, binding.document_sha256, binding.document_version) =
                            (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                             @CatalogueObservationId, @DocumentSha256, @DocumentVersion)
                  )
              ))
            LIMIT 1
            FOR UPDATE OF attempt
            """, new
        {
            reuseKeys, expectedRequestSha256, claim.ResumeResponse, recoveryAttempt,
            binding.Kind, binding.RequestKey, binding.InputRevision, binding.DocumentaryGeneration,
            binding.CatalogueObservationId, binding.DocumentSha256, binding.DocumentVersion
        }, transaction, cancellationToken: token));

        // A stored response or active submission is independent of the live provider request.
        // Only a permanent refusal requires matching the exact bytes that would be sent now.
        var selected = await SelectAsync(expectedRequestSha256: null);
        MobilityResponsesRequest? request = null;
        string? requestSha256 = null;
        if (selected is null && !claim.ResumeResponse)
        {
            request = await prepareRequest(connection, transaction, token);
            if (request is not null)
            {
                if (request.MaximumCostUsd <= 0m)
                    throw new ArgumentException("La soumission documentaire ne correspond pas au contrat de stockage.", nameof(prepareRequest));
                requestSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.Json)));
                selected = await SelectAsync(requestSha256);
            }
        }
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        if (selected is not null)
        {
            if (selected.Withdrawn || selected.RequestJson is null)
                return new(DocumentAnalysisStartKind.Withdrawn);
            var kind = selected.Status switch
            {
                "response_received" or "permanent_failure" => DocumentAnalysisStartKind.Reuse,
                "submission_started" when selected.OriginLeaseCurrent => DocumentAnalysisStartKind.InProgress,
                _ => DocumentAnalysisStartKind.Unknown
            };
            if (kind == DocumentAnalysisStartKind.Unknown && selected.Status == "submission_started")
                await ExecuteAsync(MarkUnknown, new { attemptId = selected.Id, remoteId = (string?)null });
            await BindAsync(selected.Id);
            await transaction.CommitAsync(token);
            return new(kind, new(selected.Id, selected.RequestJson, selected.ResponseJson, selected.FailureOutcome,
                selected.ContractVersion));
        }

        if (claim.ResumeResponse)
            return new(DocumentAnalysisStartKind.RecoveryInputChanged);

        if (request is null)
            return new(DocumentAnalysisStartKind.InputTooLarge);

        if (!input.MaySubmit)
            return new(DocumentAnalysisStartKind.NoProviderAccess);

        if (request.MaximumCostUsd > OpenAiBudget.DailyLimitUsd)
            return new(DocumentAnalysisStartKind.TooExpensive);

        var (budgetDay, reservedAt, reserved) = await OpenAiBudget.ReserveAsync(connection, transaction, request.MaximumCostUsd, token);
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        if (!reserved)
        {
            await OpenAiBudget.DeferAsync(connection, transaction, claim, budgetDay, request.MaximumCostUsd, input.ReuseKey, token);
            await transaction.CommitAsync(token);
            return new(DocumentAnalysisStartKind.BudgetDeferred);
        }

        var attemptId = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO knowledge.document_analysis_attempt (id, reuse_key, model, contract_version, prompt_version,
                schema_version, pricing_version, request_sha256, request_json, origin_kind, origin_request_key,
                origin_lease_token, budget_day, reserved_cost_usd, status, submitted_at)
            VALUES (@attemptId, @ReuseKey, @Model, @ContractVersion, @PromptVersion, @SchemaVersion, @PricingVersion,
                @RequestSha256, @RequestJson, @Kind, @RequestKey, @LeaseToken, @budgetDay::date,
                @MaximumCostUsd, 'submission_started', @reservedAt)
            """, new
        {
            attemptId, input.ReuseKey, input.Model, input.ContractVersion, input.PromptVersion, input.SchemaVersion,
            request.PricingVersion, RequestSha256 = requestSha256, RequestJson = request.Json,
            claim.Kind, claim.RequestKey, claim.LeaseToken, budgetDay, reservedAt, request.MaximumCostUsd
        });
        await BindAsync(attemptId);
        await transaction.CommitAsync(token);
        return new(DocumentAnalysisStartKind.Submit, new(attemptId, request.Json, null, null, input.ContractVersion));
    }

    public async Task<bool> RecordResponseAsync(Guid attemptId, EnrichmentClaim claim, DocumentAnalysisInput input,
        string responseJson, string? remoteId, string? usageJson, decimal? costUsd, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Withdrawals lock the binding before redacting the attempt. Serialize settlement in that same order.
        var bindingActive = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM knowledge.document_analysis_binding
                WHERE (attempt_id, catalogue_observation_id, kind, request_key, input_revision,
                       documentary_generation, document_sha256, document_version) =
                      (@attemptId, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision,
                       @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
                  AND withdrawn_at IS NULL
                FOR SHARE
            )
            """, new
        {
            attemptId, input.CatalogueObservationId, claim.Kind, claim.RequestKey, claim.InputRevision,
            claim.DocumentaryGeneration, input.DocumentSha256, input.DocumentVersion
        }, transaction, cancellationToken: token));
        await OpenAiBudget.RecordResponseAsync(connection, transaction, attemptId, responseJson, remoteId, usageJson, costUsd, token);
        await transaction.CommitAsync(token);
        return bindingActive;
    }

    // The caller has established that the provider never executed this submission.
    public Task RecordFailureAsync(Guid attemptId, string outcome, bool retryable, CancellationToken token) => ExecuteAsync("""
        WITH failed AS (
            UPDATE knowledge.document_analysis_attempt
            SET status = @status, settled_cost_usd = 0, validation_outcome = @outcome,
                updated_at = clock_timestamp(), validated_at = clock_timestamp()
            WHERE id = @attemptId AND status IN ('submission_started', 'outcome_unknown')
            RETURNING budget_day, reserved_cost_usd
        )
        UPDATE knowledge.document_analysis_daily_budget AS budget
        SET reserved_usd = budget.reserved_usd - failed.reserved_cost_usd
        FROM failed WHERE budget.budget_day = failed.budget_day
        """, new { attemptId, outcome, status = retryable ? "retryable_failure" : "permanent_failure" }, token);

    private const string MarkUnknown = """
        UPDATE knowledge.document_analysis_attempt
        SET status = 'outcome_unknown', remote_id = COALESCE(remote_id, @remoteId), updated_at = clock_timestamp()
        WHERE id = @attemptId AND status = 'submission_started'
        """;

    public Task MarkUnknownAsync(Guid attemptId, CancellationToken token, string? remoteId = null) =>
        ExecuteAsync(MarkUnknown, new { attemptId, remoteId }, token);

    private async Task ExecuteAsync(string sql, object parameters, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: token));
    }

    private sealed record AnalysisEligibility(bool CatalogueCurrent, bool Withdrawn);

    private sealed record SelectedAttempt(Guid Id, string? RequestJson, string? ResponseJson, string? FailureOutcome,
        string Status, string ContractVersion, bool Withdrawn, bool OriginLeaseCurrent);
}
