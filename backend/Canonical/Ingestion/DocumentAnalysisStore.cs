using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal enum DocumentAnalysisStartKind
{
    Submit,
    BatchPending,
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
    string SchemaVersion, long? CatalogueObservationId, DateOnly OpinionOn, string ReferenceUrl, string DocumentSha256,
    string DocumentVersion, bool MaySubmit = true, IReadOnlyList<string>? RecoveryReuseKeys = null,
    long? InputDocumentId = null, string[]? DocumentAliases = null, byte[]? DocumentaryInput = null,
    string? BatchProjectId = null, long? ExpectedSourceRevision = null, string? SourceEditionSha256 = null)
{
    public override string ToString() => $"{nameof(DocumentAnalysisInput)} {{ Model = {Model}, ContractVersion = {ContractVersion} }}";
}

internal sealed record DocumentAnalysisAttempt(Guid Id, string RequestJson, string? ResponseJson, string? FailureOutcome,
    string ContractVersion)
{
    public override string ToString() => $"{nameof(DocumentAnalysisAttempt)} {{ Id = {Id} }}";
}

internal sealed record DocumentAnalysisStart(DocumentAnalysisStartKind Kind, DocumentAnalysisAttempt? Attempt = null);

internal sealed record CapturedAnalysisInput(string? Payload);

internal sealed record SenateAnalysisCapture(string Mode, string Selector, string? ArchiveSession, string ExecutionOrigin);

internal sealed class DocumentAnalysisStore(NpgsqlDataSource dataSource)
{
    public const string BudgetDeferredOutcome = OpenAiBudget.DeferredOutcome;
    public const string BatchPendingOutcome = "openai-batch-pending";
    internal static bool IsDocumentAnalysis(string kind) =>
        kind is HatvpMobilityOpinionObservations.Source or SenatHearingObservations.Source or JorfConnector.Source
            or CanonicalBodaccMandates.Source or EcologieBiographyConnector.Source or AssembleeHearingConnector.Source
            or BercyBiographyConnector.Source or HatvpConnector.Source;

    public async Task<long> CaptureBodaccInputAsync(string requestKey, long positionObservationId, string sha256,
        string version, DateTimeOffset collectedAt, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.document AS captured
                (source, external_id, version, producer, title, url, license, collected_at, sha256, analysis_input)
            VALUES ('bodacc', @requestKey, 'analysis-input:' || @version, 'DILA / BODACC',
                'Extraits des avis concernant un mandat social déclaré',
                @CatalogueUrl, 'Licence ouverte 2.0',
                @collectedAt, @sha256, jsonb_build_object('PositionObservationId', @positionObservationId))
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = captured.sha256
            RETURNING id
            """, new
        {
            requestKey,
            positionObservationId,
            sha256,
            version,
            collectedAt = collectedAt.ToUniversalTime(),
            CanonicalBodaccMandates.CatalogueUrl
        }, cancellationToken: token));
    }

    public async Task<string> QueueDocumentAsync(string kind, ObservationDocument document, string[] aliases,
        byte[] fingerprint, CollectionLease? collectionLease, CancellationToken token,
        SenateAnalysisCapture? capture = null, string? analysisInput = null, EnrichmentClaim? claim = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@kind) ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = @kind FOR NO KEY UPDATE;
            """, new { kind }, transaction, cancellationToken: token));
        if (claim is not null && !await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return "superseded";

        var withdrawn = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT knowledge.document_analysis_withdrawn(@kind, NULL, @ExternalId, @Version, @Sha256, NULL, @aliases)
            """, new { kind, document.ExternalId, document.Version, document.Sha256, aliases }, transaction,
            cancellationToken: token));
        if (withdrawn)
            return "withdrawn";

        var (_, outcome) = await QueueCapturedDocumentAsync(connection, transaction, kind, document, fingerprint,
            collectionLease, token, analysisInput, capture);
        await transaction.CommitAsync(token);
        return outcome;
    }

    internal static async Task<(long Id, string Outcome)> QueueCapturedDocumentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string kind, ObservationDocument document, byte[] fingerprint, CollectionLease? collectionLease,
        CancellationToken token, string? analysisInput = null, SenateAnalysisCapture? capture = null)
    {
        if (kind == BercyBiographyConnector.Source)
        {
            var withdrawn = await connection.QuerySingleAsync<bool?>(new CommandDefinition("""
                SELECT CASE WHEN @Version = @Contract AND @ExternalId ~ '^bercy-biographies:notice:[1-9][0-9]{0,9}$'
                    AND jsonb_typeof(@analysisInput::jsonb -> 'Aliases') = 'array'
                THEN knowledge.document_analysis_withdrawn(@kind, NULL, @ExternalId, @Version, @Sha256, NULL,
                    ARRAY(SELECT jsonb_array_elements_text(@analysisInput::jsonb -> 'Aliases'))) END
                """, new { kind, document.ExternalId, document.Version, document.Sha256, analysisInput,
                    BercyBiographyReading.Contract }, transaction, cancellationToken: token));
            if (withdrawn is null)
                throw new ArgumentException("La capture ne correspond pas au contrat documentaire de Bercy.", nameof(analysisInput));
            if (withdrawn.Value)
                return (0, "withdrawn");
        }

        var queued = await connection.QuerySingleAsync<CapturedRequest>(new CommandDefinition("""
            WITH captured AS (
                INSERT INTO ingestion.document AS document (source, external_id, version, producer, title, url,
                    license, collected_at, sha256, analysis_input)
                VALUES (@kind, @ExternalId, 'analysis-input:' || @Version, @Producer, @Title, @Url, @License,
                    @CollectedAt, @Sha256, @analysisInput::jsonb)
                ON CONFLICT (source, external_id, version, sha256) DO UPDATE
                SET collected_at = GREATEST(document.collected_at, EXCLUDED.collected_at)
                RETURNING id
            ), queued AS (
            INSERT INTO knowledge.enrichment_request AS request
                (kind, request_key, input_revision, documentary_input, priority, senate_analysis_capture)
            SELECT @kind, @ExternalId, id, @fingerprint, 0,
                   CASE WHEN @Mode::text IS NOT NULL THEN jsonb_build_object(
                       'Mode', @Mode::text, 'Selector', @Selector::text, 'ArchiveSession', @ArchiveSession::text,
                       'ExecutionOrigin', @ExecutionOrigin::text)
                   END
            FROM captured
            ON CONFLICT (kind, request_key) DO UPDATE
            SET input_revision = EXCLUDED.input_revision, documentary_input = EXCLUDED.documentary_input,
                documentary_generation = request.documentary_generation + CASE
                    WHEN (request.input_revision, request.documentary_input) IS DISTINCT FROM
                         (EXCLUDED.input_revision, EXCLUDED.documentary_input) THEN 1 ELSE 0 END,
                senate_analysis_capture = CASE
                    WHEN (request.input_revision, request.documentary_input) IS DISTINCT FROM
                         (EXCLUDED.input_revision, EXCLUDED.documentary_input) THEN EXCLUDED.senate_analysis_capture
                    ELSE request.senate_analysis_capture END,
                next_attempt_at = statement_timestamp(),
                outcome = NULL, attempts = 0, analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
            WHERE ((request.input_revision, request.documentary_input) IS DISTINCT FROM
                    (EXCLUDED.input_revision, EXCLUDED.documentary_input)
                    OR (request.lease_token IS NULL AND (request.outcome IN ('openai-access-rejected', 'openai-recovery-input-changed')
                        OR (@kind = 'ecologie-biographies' AND request.outcome IN ('transfer-pending', 'ecologie-capture-changed'))
                        OR (@kind = 'bercy-biographies' AND request.outcome IN ('transfer-pending', 'bercy-capture-changed'))
                        OR (@kind = 'hatvp' AND request.outcome IN ('transfer-pending', 'hatvp-capture-changed', 'superseded')))))
              AND EXISTS (SELECT FROM ingestion.document AS previous
                          WHERE (previous.source, previous.id) = (request.kind, request.input_revision)
                            AND previous.collected_at <= @CollectedAt)
            RETURNING input_revision
            )
            SELECT captured.id, EXISTS (SELECT FROM queued) AS Queued FROM captured
            """, new
        {
            kind,
            document.ExternalId,
            document.Version,
            document.Producer,
            document.Title,
            document.Url,
            document.License,
            document.CollectedAt,
            document.Sha256,
            fingerprint,
            analysisInput,
            capture?.Mode,
            capture?.Selector,
            capture?.ArchiveSession,
            capture?.ExecutionOrigin
        }, transaction, cancellationToken: token));
        if (collectionLease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, collectionLease, token);
        return (queued.Id, queued.Queued ? "analysis-queued" : "unchanged");
    }

    private sealed record CapturedRequest(long Id, bool Queued);

    internal async Task<CapturedAnalysisInput?> ReadCapturedInputAsync(EnrichmentClaim claim, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<CapturedAnalysisInput>(new CommandDefinition("""
            SELECT captured.analysis_input::text AS "Payload"
            FROM knowledge.enrichment_request AS request
            JOIN ingestion.document AS captured ON (captured.source, captured.id) = (request.kind, request.input_revision)
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.lease_token) =
                (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
              AND captured.external_id = @RequestKey
            """, claim, cancellationToken: token));
    }

    internal async Task<SenateAnalysisCapture?> ReadSenateCaptureAsync(EnrichmentClaim claim,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<SenateAnalysisCapture>(new CommandDefinition("""
            SELECT senate_analysis_capture->>'Mode' AS "Mode", senate_analysis_capture->>'Selector' AS "Selector",
                   senate_analysis_capture->>'ArchiveSession' AS "ArchiveSession",
                   senate_analysis_capture->>'ExecutionOrigin' AS "ExecutionOrigin"
            FROM knowledge.enrichment_request
            WHERE (kind, request_key, input_revision, documentary_generation, lease_token) =
                  (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
              AND senate_analysis_capture IS NOT NULL
            """, new { claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration, claim.LeaseToken },
            cancellationToken: token));
    }

    public async Task<DocumentAnalysisStart> BeginAsync(EnrichmentClaim claim, DocumentAnalysisInput input,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<OpenAiRequest?>> prepareRequest,
        CancellationToken token)
    {
        var supported = claim.Kind switch
        {
            HatvpMobilityOpinionObservations.Source => input.CatalogueObservationId.HasValue && input.InputDocumentId is null,
            SenatHearingObservations.Source or JorfConnector.Source or AssembleeHearingConnector.Source =>
                input.CatalogueObservationId is null && input.InputDocumentId == claim.InputRevision
                && input.DocumentAliases is { Length: > 0 } && input.DocumentaryInput is { Length: 32 },
            EcologieBiographyConnector.Source =>
                input.CatalogueObservationId is null && input.InputDocumentId == claim.InputRevision
                && input.DocumentAliases is { Length: > 0 } && input.DocumentaryInput is { Length: 32 }
                && input.ExpectedSourceRevision.HasValue,
            BercyBiographyConnector.Source =>
                input.CatalogueObservationId is null && input.InputDocumentId == claim.InputRevision
                && input.DocumentAliases is { Length: > 0 } && input.DocumentaryInput is { Length: 32 }
                && input.ExpectedSourceRevision.HasValue
                && input.DocumentVersion == BercyBiographyReading.Contract && input.ContractVersion == BercyBiographyReading.Contract,
            HatvpConnector.Source => claim.RequestKey == HatvpDeclarationAnalysis.RequestKey
                && input.CatalogueObservationId is null && input.InputDocumentId == claim.InputRevision
                && input.DocumentAliases is { Length: > 0 } && input.DocumentaryInput is { Length: 32 }
                && input.ExpectedSourceRevision.HasValue && input.SourceEditionSha256 is { Length: 64 }
                && input.DocumentVersion == HatvpDeclarationAnalysis.Contract && input.ContractVersion == HatvpDeclarationAnalysis.Contract,
            CanonicalBodaccMandates.Source =>
                input.CatalogueObservationId is null && input.InputDocumentId is not null && input.DocumentAliases is { Length: > 0 },
            _ => false
        };
        if (!supported || (input.BatchProjectId is not null && claim.Kind != JorfConnector.Source) ||
            string.IsNullOrEmpty(input.DocumentSha256) || string.IsNullOrEmpty(input.DocumentVersion))
            throw new ArgumentException("La soumission documentaire ne correspond pas au contrat de stockage.", nameof(input));

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        Task<int> ExecuteAsync(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args,
            transaction, cancellationToken: token));

        var binding = new
        {
            claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
            input.CatalogueObservationId, input.DocumentSha256, input.DocumentVersion, input.InputDocumentId, input.DocumentAliases
        };

        // Respect the same source -> request lock order as SnapshotStore.
        await ExecuteAsync("""
            SELECT revision FROM ingestion.source WHERE key IN (@Catalogue, @Kind) ORDER BY key FOR SHARE
            """, new
        {
            Catalogue = claim.Kind switch
            {
                HatvpMobilityOpinionObservations.Source => EthicsConnector.Source,
                CanonicalBodaccMandates.Source => HatvpConnector.Source,
                _ => claim.Kind
            },
            claim.Kind
        });
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return new(DocumentAnalysisStartKind.Superseded);

        // Distinct catalogue requests can select the same analysis. The database index also enforces that selection.
        await ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('document-analysis:' || @ReuseKey, 0))", input);
        Guid? recoveryAttempt = claim.ResumeResponse && Guid.TryParse(claim.Continuation, out var attemptIdToResume)
            ? attemptIdToResume : null;
        var eligibility = await connection.QuerySingleAsync<AnalysisEligibility>(new CommandDefinition("""
            SELECT CASE WHEN @CatalogueObservationId IS NOT NULL THEN EXISTS (
                SELECT FROM read_model.prevention_proof AS proof
                JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
                WHERE proof.id = @CatalogueObservationId AND proof.external_id = @RequestKey
                  AND opinion.reference_url = @ReferenceUrl AND opinion.opinion_on = @OpinionOn::date
            ) ELSE EXISTS (
                SELECT FROM ingestion.document AS captured
                WHERE (captured.source, captured.id, captured.external_id, captured.url, captured.sha256, captured.version) =
                      (@Kind, @InputDocumentId, @RequestKey, @ReferenceUrl, @DocumentSha256, 'analysis-input:' || @DocumentVersion)
                  AND CASE WHEN @Kind = 'bodacc' THEN EXISTS (
                      SELECT FROM ingestion.observation AS observed
                      CROSS JOIN LATERAL (
                          SELECT position.position_key
                          FROM ingestion.current_hatvp_bodacc_position AS position
                          WHERE (position.position_observation_id, position.batch_id) = (observed.id, observed.batch_id)
                          OFFSET 0
                      ) AS current_position
                      WHERE observed.id = CASE
                          WHEN pg_input_is_valid(captured.analysis_input->>'PositionObservationId', 'bigint')
                          THEN (captured.analysis_input->>'PositionObservationId')::bigint
                      END
                        AND current_position.position_key = @RequestKey
                        AND captured.analysis_input->>'PositionObservationId' = observed.id::text
                  ) ELSE EXISTS (
                      SELECT FROM knowledge.enrichment_request AS request
                      WHERE (request.kind, request.request_key, request.input_revision, request.documentary_input) =
                            (@Kind, @RequestKey, @InputDocumentId, @DocumentaryInput)
                  ) END
                  AND (@ExpectedSourceRevision::bigint IS NULL OR (captured.analysis_input IS NOT NULL AND EXISTS (
                      SELECT FROM ingestion.source WHERE key = @Kind AND revision = @ExpectedSourceRevision
                  )))
                  AND (@Kind NOT IN ('bercy-biographies', 'hatvp') OR captured.analysis_input -> 'Aliases' = to_jsonb(@DocumentAliases::text[]))
                  AND (@SourceEditionSha256::text IS NULL OR captured.analysis_input ->> 'ExportSha256' = @SourceEditionSha256)
            ) END AS "InputCurrent", knowledge.document_analysis_withdrawn(
                @Kind, @CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256,
                @recoveryAttempt, @DocumentAliases) AS "Withdrawn"
            """, new
        {
            claim.Kind, claim.RequestKey, input.CatalogueObservationId, input.ReferenceUrl, input.DocumentVersion,
            input.DocumentSha256, input.InputDocumentId, input.DocumentAliases, input.DocumentaryInput,
            input.ExpectedSourceRevision, input.SourceEditionSha256, recoveryAttempt,
            OpinionOn = FormattableString.Invariant($"{input.OpinionOn:yyyy-MM-dd}")
        }, transaction, cancellationToken: token));
        if (eligibility.Withdrawn)
            return new(DocumentAnalysisStartKind.Withdrawn);
        if (!eligibility.InputCurrent)
            return new(DocumentAnalysisStartKind.Superseded);

        Task BindAsync(Guid attemptId) => ExecuteAsync("""
            WITH binding AS (
                INSERT INTO knowledge.document_analysis_binding (attempt_id, catalogue_observation_id, kind, request_key,
                    input_revision, documentary_generation, document_sha256, document_version, input_document_id, document_aliases)
                VALUES (@attemptId, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                    @DocumentSha256, @DocumentVersion, @InputDocumentId, @DocumentAliases)
                ON CONFLICT DO NOTHING
            )
            UPDATE knowledge.enrichment_request SET continuation = @attemptId::text
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new { attemptId, claim.LeaseToken, binding.CatalogueObservationId, binding.Kind, binding.RequestKey,
                binding.InputRevision, binding.DocumentaryGeneration, binding.DocumentSha256, binding.DocumentVersion,
                binding.InputDocumentId, binding.DocumentAliases });

        Task AwaitBatchAsync() => ExecuteAsync("""
            UPDATE knowledge.enrichment_request
            SET outcome = @BatchPendingOutcome, next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL,
                analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new { BatchPendingOutcome, claim.Kind, claim.RequestKey, claim.LeaseToken });

        string[] reuseKeys = claim.ResumeResponse && input.RecoveryReuseKeys is { } historical
            ? [input.ReuseKey, ..historical] : [input.ReuseKey];
        Task<SelectedAttempt?> SelectAsync(string? expectedRequestSha256) =>
            connection.QuerySingleOrDefaultAsync<SelectedAttempt>(new CommandDefinition("""
            SELECT attempt.id, attempt.request_json AS "RequestJson", attempt.response_json AS "ResponseJson",
                   CASE WHEN attempt.status = 'permanent_failure' THEN attempt.validation_outcome END AS "FailureOutcome",
                   attempt.status, attempt.contract_version AS "ContractVersion", attempt.batch_project_id IS NOT NULL AS "Batch",
                   knowledge.document_analysis_withdrawn(@Kind, @CatalogueObservationId, @RequestKey, @DocumentVersion,
                       @DocumentSha256, attempt.id, @DocumentAliases) AS "Withdrawn",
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
                             binding.document_sha256, binding.document_version) =
                            (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
                        AND binding.catalogue_observation_id IS NOT DISTINCT FROM @CatalogueObservationId
                        AND binding.input_document_id IS NOT DISTINCT FROM @InputDocumentId
                  )
              ))
            LIMIT 1
            FOR UPDATE OF attempt
            """, new
        {
            reuseKeys, expectedRequestSha256, claim.ResumeResponse, recoveryAttempt,
            binding.Kind, binding.RequestKey, binding.InputRevision, binding.DocumentaryGeneration,
            binding.CatalogueObservationId, binding.DocumentSha256, binding.DocumentVersion, binding.InputDocumentId,
            binding.DocumentAliases
        }, transaction, cancellationToken: token));

        // A stored response or active submission is independent of the live provider request.
        // Only a permanent refusal requires matching the exact bytes that would be sent now.
        var selected = await SelectAsync(expectedRequestSha256: null);
        OpenAiRequest? request = null;
        string? requestSha256 = null;
        if (selected is null && !claim.ResumeResponse)
        {
            request = await prepareRequest(connection, transaction, token);
            if (request is not null)
            {
                if (request.MaximumCostUsd <= 0m)
                    throw new ArgumentException("La soumission documentaire ne correspond pas au contrat de stockage.", nameof(prepareRequest));
                requestSha256 = request.ComputeSha256();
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
                "submission_started" when selected.Batch => DocumentAnalysisStartKind.BatchPending,
                "submission_started" when selected.OriginLeaseCurrent => DocumentAnalysisStartKind.InProgress,
                _ => DocumentAnalysisStartKind.Unknown
            };
            if (kind == DocumentAnalysisStartKind.Unknown && selected.Status == "submission_started")
                await ExecuteAsync(MarkUnknown, new { attemptId = selected.Id, remoteId = (string?)null });
            await BindAsync(selected.Id);
            if (kind == DocumentAnalysisStartKind.BatchPending)
                await AwaitBatchAsync();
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

        var result = await OpenAiBudget.StartAttemptAsync(connection, transaction, claim, input.ReuseKey, input.Model,
            input.ContractVersion, input.PromptVersion, input.SchemaVersion, request, requestSha256, token, input.BatchProjectId);
        if (result.Attempt is { } attempt)
        {
            await BindAsync(attempt.Id);
            if (input.BatchProjectId is not null)
                await AwaitBatchAsync();
        }
        if (result.Kind is DocumentAnalysisStartKind.Submit or DocumentAnalysisStartKind.BudgetDeferred)
            await transaction.CommitAsync(token);
        return result.Attempt is not null && input.BatchProjectId is not null
            ? result with { Kind = DocumentAnalysisStartKind.BatchPending } : result;
    }

    internal async Task<bool> MaySubmitAsync(Guid attemptId, EnrichmentClaim claim, DocumentAnalysisInput input,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM knowledge.enrichment_request AS request
                JOIN knowledge.document_analysis_binding AS binding
                    ON (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                        (request.kind, request.request_key, request.input_revision, request.documentary_generation)
                WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.lease_token) =
                        (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
                  AND request.lease_expires_at > statement_timestamp() AND request.documentary_input = @DocumentaryInput
                  AND binding.attempt_id = @attemptId AND binding.withdrawn_at IS NULL
                  AND (@SourceEditionSha256::text IS NULL OR EXISTS (
                      SELECT FROM ingestion.source AS source
                      JOIN ingestion.document AS captured ON captured.source = source.key AND captured.id = request.input_revision
                      WHERE source.key = request.kind AND source.revision = @ExpectedSourceRevision
                        AND captured.analysis_input ->> 'ExportSha256' = @SourceEditionSha256
                        AND NOT knowledge.document_analysis_withdrawn(binding.kind, NULL, binding.request_key,
                            binding.document_version, binding.document_sha256, binding.attempt_id, binding.document_aliases)
                  ))
            )
            """, new { attemptId, claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
                claim.LeaseToken, input.DocumentaryInput, input.SourceEditionSha256, input.ExpectedSourceRevision }, cancellationToken: token));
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
                WHERE (attempt_id, kind, request_key, input_revision,
                       documentary_generation, document_sha256, document_version) =
                      (@attemptId, @Kind, @RequestKey, @InputRevision,
                       @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
                  AND catalogue_observation_id IS NOT DISTINCT FROM @CatalogueObservationId
                  AND input_document_id IS NOT DISTINCT FROM @InputDocumentId
                  AND withdrawn_at IS NULL
                FOR SHARE
            )
            """, new
        {
            attemptId, input.CatalogueObservationId, claim.Kind, claim.RequestKey, claim.InputRevision,
            claim.DocumentaryGeneration, input.DocumentSha256, input.DocumentVersion, input.InputDocumentId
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

    private sealed record AnalysisEligibility(bool InputCurrent, bool Withdrawn);

    private sealed record SelectedAttempt(Guid Id, string? RequestJson, string? ResponseJson, string? FailureOutcome,
        string Status, string ContractVersion, bool Batch, bool Withdrawn, bool OriginLeaseCurrent);
}
