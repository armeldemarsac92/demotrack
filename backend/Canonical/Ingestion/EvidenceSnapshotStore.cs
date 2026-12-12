using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed partial class SnapshotStore
{
    public Task<SnapshotResult> AcceptEmployerAffiliationAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        byte[] documentaryInput, CancellationToken token)
    {
        if (snapshot.Source != EmployerAffiliationConnector.Source || snapshot.Source != claim.Kind ||
            snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, documentaryInput: documentaryInput);
    }

    public Task<SnapshotResult> AcceptGroupeSosSearchResultAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentarySearchInput? documentaryInput, bool matchesLead, CancellationToken token)
    {
        if (snapshot.Source != GroupeSosNewsConnector.Source || claim.Kind != snapshot.Source ||
            !snapshot.TrackDocumentCorrections || snapshot.PublicationScope != snapshot.Document.ExternalId)
            throw new ArgumentException("L’actualité ne correspond pas à la vérification d’affiliation du Groupe SOS.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, requireGroupeSosCorrection: !matchesLead,
            documentaryInput: matchesLead ? documentaryInput?.Fingerprint : null,
            documentaryPremiseObservationIds: matchesLead ? documentaryInput?.PremiseObservationIds : null);
    }

    private static Task<bool> IsGroupeSosCorrectionAsync(ObservationSnapshot snapshot, string publicationScope,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.source_scope AS current
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                    = (current.source, current.scope, current.revision)
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE current.source = @Source AND current.scope = @PublicationScope
                  AND document.url = @Url AND document.sha256 <> @Sha256
            )
            """, new { snapshot.Source, PublicationScope = publicationScope, snapshot.Document.Url, snapshot.Document.Sha256 },
            transaction, cancellationToken: token));

    public Task<SnapshotResult> AcceptEvidenceAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        long catalogueObservationId, DateOnly opinionOn, CancellationToken token)
    {
        if (snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, supportingEvidence: new EvidenceCatalogueReference(catalogueObservationId, claim.RequestKey, opinionOn));
    }

    public Task<SnapshotResult> AcceptAnalysisProposalAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token)
    {
        if (snapshot.Source != HatvpMobilityOpinionObservations.Source || snapshot.Source != claim.Kind ||
            snapshot.PublicationScope != MobilityDocumentReading.ProposalScope(claim.RequestKey, attemptId) ||
            snapshot.Document.Url != input.ReferenceUrl || snapshot.Document.Sha256 != input.DocumentSha256 ||
            snapshot.Observations.Any(observation => observation.Evidence.IsPublic))
            throw new ArgumentException("Le lot de propositions doit être restreint et rattaché à sa réponse.", nameof(snapshot));

        return AcceptAnalysisAsync(snapshot, claim, input, attemptId, responseJson, token, publishes: false);
    }

    public Task<SnapshotResult> AcceptAnalysisPublicationAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token)
    {
        var sourceMatches = claim.Kind switch
        {
            HatvpMobilityOpinionObservations.Source => input.CatalogueObservationId.HasValue &&
                snapshot.Document.ExternalId == $"{claim.Kind}:{claim.RequestKey}",
            SenatHearingObservations.Source => input.InputDocumentId == claim.InputRevision &&
                snapshot.Document.ExternalId == claim.RequestKey && input.DocumentAliases is { } aliases &&
                snapshot.DocumentWithdrawalAliases is { } expected && aliases.SequenceEqual(expected),
            _ => false
        };
        if (!sourceMatches || snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey ||
            snapshot.Document.Url != input.ReferenceUrl || snapshot.Document.Sha256 != input.DocumentSha256 ||
            snapshot.Document.Version != input.DocumentVersion)
            throw new ArgumentException("Le lot publié doit correspondre à la réponse et au document.", nameof(snapshot));

        if (!snapshot.Observations.Any(observation => observation is PositionObservation))
            return Task.FromResult(new SnapshotResult(null, 0, "no-result", 0));

        return AcceptAnalysisAsync(snapshot, claim, input, attemptId, responseJson, token, publishes: true);
    }

    private Task<SnapshotResult> AcceptAnalysisAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token, bool publishes) =>
        AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken), token, claim,
            supportingEvidence: input.CatalogueObservationId is { } catalogueObservationId
                ? new EvidenceCatalogueReference(catalogueObservationId, claim.RequestKey, input.OpinionOn) : null,
            senateHearing: input.InputDocumentId.HasValue ? new("manual", new Uri(input.ReferenceUrl).AbsolutePath) : null,
            analysis: new AnalysisBinding(attemptId, claim, input, responseJson, publishes));

    private sealed record EvidenceCatalogueReference(long ObservationId, string RequestKey, DateOnly OpinionOn);

    private const string EvidenceIsCurrent = """
        SELECT EXISTS (
            SELECT FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.id = @ObservationId AND proof.external_id = @RequestKey
              AND opinion.reference_url = @Url AND opinion.opinion_on = @OpinionOn
        )
        """;

    private sealed record AnalysisBindingState(bool Withdrawn, bool ResponseCurrent, Guid? BoundBatchId, long? BoundRevision,
        Guid? ReusableBatchId, long? ReusableRevision);

    private sealed record CurrentAnalysisPublication(Guid? BatchId, long? Revision, bool Reused,
        bool PreservesPublicEvidence, bool AdmissionBlocked);

    private sealed class AnalysisBinding(Guid attemptId, EnrichmentClaim claim, DocumentAnalysisInput input,
        string responseJson, bool publishes)
    {
        public bool Publishes { get; } = publishes;

        private const string AdmissionKey = """
            (binding.kind, binding.request_key, binding.documentary_generation,
             binding.document_sha256, binding.document_version) =
            (@Kind, @RequestKey, @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
            AND binding.catalogue_observation_id IS NOT DISTINCT FROM @CatalogueObservationId
            AND binding.input_document_id IS NOT DISTINCT FROM @InputDocumentId
            """;
        private const string BindingKey = AdmissionKey + " AND binding.attempt_id = @attemptId AND binding.input_revision = @InputRevision";

        private object Parameters(Guid? batchId = null) => new
        {
            attemptId, claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
            input.CatalogueObservationId, input.ReferenceUrl, input.DocumentSha256, input.DocumentVersion,
            input.InputDocumentId, input.DocumentAliases,
            responseJson, batchId, Publishes
        };

        public Task<AnalysisBindingState?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            CancellationToken token) => connection.QuerySingleOrDefaultAsync<AnalysisBindingState>(new CommandDefinition($"""
            WITH locked AS MATERIALIZED (
                SELECT binding.input_revision, binding.withdrawn_at,
                    CASE WHEN NOT @Publishes THEN coalesce(binding.proposal_batch_id, binding.admitted_batch_id) END AS batch_id
                FROM knowledge.document_analysis_binding AS binding
                WHERE {AdmissionKey} AND binding.attempt_id = @attemptId
                  AND (binding.input_revision = @InputRevision OR (@Publishes AND binding.admitted_batch_id IS NOT NULL))
                ORDER BY binding.input_revision
                FOR NO KEY UPDATE OF binding
            )
            SELECT (locked.withdrawn_at IS NOT NULL OR knowledge.document_analysis_withdrawn(
                @Kind, @CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256,
                @attemptId, @DocumentAliases)) AS "Withdrawn",
                EXISTS (
                    SELECT FROM knowledge.document_analysis_attempt
                    WHERE id = @attemptId AND status = 'response_received' AND response_json = @responseJson
                      AND payload_redacted_at IS NULL
                ) AS "ResponseCurrent",
                locked.batch_id AS "BoundBatchId", bound.revision AS "BoundRevision",
                reusable.id AS "ReusableBatchId", reusable.revision AS "ReusableRevision"
            FROM locked
            LEFT JOIN ingestion.batch AS bound ON bound.id = locked.batch_id
            LEFT JOIN LATERAL (
                SELECT batch.id, batch.revision
                FROM knowledge.document_analysis_binding AS binding
                JOIN ingestion.batch AS batch ON batch.id = binding.proposal_batch_id
                WHERE (binding.attempt_id, binding.kind, binding.request_key, binding.document_sha256, binding.document_version)
                    = (@attemptId, @Kind, @RequestKey, @DocumentSha256, @DocumentVersion)
                  AND binding.withdrawn_at IS NULL
                ORDER BY batch.revision DESC
                LIMIT 1
            ) AS reusable ON NOT @Publishes AND locked.batch_id IS NULL
            WHERE locked.input_revision = @InputRevision
            """, Parameters(), transaction, cancellationToken: token));

        public async Task<SnapshotResult?> CheckPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            long sourceRevision, CancellationToken token)
        {
            var current = await connection.QuerySingleAsync<CurrentAnalysisPublication>(new CommandDefinition($"""
                WITH current_batch AS (
                    SELECT batch.id, batch.revision, document.sha256, document.version
                    FROM ingestion.source_scope AS current
                    JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                        = (current.source, current.scope, current.revision)
                    JOIN ingestion.document AS document ON document.id = batch.document_id
                    WHERE (current.source, current.scope) = (@Kind, @RequestKey)
                      AND (@InputDocumentId IS NOT NULL OR document.url = @ReferenceUrl)
                )
                SELECT current_batch.id AS "BatchId", current_batch.revision AS "Revision",
                    EXISTS (
                        SELECT FROM knowledge.document_analysis_binding AS binding
                        WHERE binding.admitted_batch_id = current_batch.id AND binding.withdrawn_at IS NULL
                          AND (binding.attempt_id, binding.kind, binding.request_key, binding.document_sha256, binding.document_version)
                            = (@attemptId, @Kind, @RequestKey, @DocumentSha256, @DocumentVersion)
                          AND current_batch.sha256 = @DocumentSha256
                    ) AS "Reused",
                    EXISTS (
                        SELECT FROM ingestion.position_observation AS position
                        JOIN LATERAL ingestion.public_observation_by_id(position.observation_id) AS proof ON true
                        WHERE position.batch_id = current_batch.id
                          AND (current_batch.sha256 = @DocumentSha256 OR starts_with(current_batch.version, 'rules:')
                               OR @InputDocumentId IS NOT NULL)
                    ) AS "PreservesPublicEvidence",
                    EXISTS (
                        SELECT FROM knowledge.document_analysis_binding AS binding
                        WHERE {AdmissionKey} AND binding.admitted_batch_id IS NOT NULL
                          AND (binding.attempt_id <> @attemptId OR binding.withdrawn_at IS NOT NULL)
                    ) AS "AdmissionBlocked"
                FROM (VALUES (1)) AS requested LEFT JOIN current_batch ON true
                """, Parameters(), transaction, cancellationToken: token));

            if (current is { BatchId: { } batchId, Revision: { } revision })
            {
                if (current.Reused)
                    return new SnapshotResult(batchId, revision, "unchanged", 0);
                // Qualified links can depend on the accepted PDF and on observation keys from the former rules.
                if (current.PreservesPublicEvidence)
                    return new SnapshotResult(batchId, revision, "preserved-current-edition", 0);
            }
            return current.AdmissionBlocked ? new SnapshotResult(null, sourceRevision, "superseded", 0) : null;
        }

        public async Task LinkProposalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
            CancellationToken token)
        {
            var linked = await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE knowledge.document_analysis_binding AS binding SET proposal_batch_id = @batchId
                WHERE {BindingKey}
                  AND binding.withdrawn_at IS NULL AND binding.proposal_batch_id IS NULL AND binding.admitted_batch_id IS NULL
                """, Parameters(batchId), transaction, cancellationToken: token));
            if (linked != 1)
                throw new InvalidOperationException("Le rattachement de la proposition HATVP a changé.");
        }

        public async Task LinkPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
            CancellationToken token)
        {
            // A reappearing PDF moves this attempt's admission after an intervening capture.
            // The first admitting input revision owns the pointer. Its former batch stays in the journal.
            var linked = await connection.ExecuteAsync(new CommandDefinition($"""
                WITH previous_admission AS (
                    SELECT binding.input_revision
                    FROM knowledge.document_analysis_binding AS binding
                    WHERE {AdmissionKey} AND binding.admitted_batch_id IS NOT NULL
                )
                UPDATE knowledge.document_analysis_binding AS binding
                SET admitted_batch_id = @batchId, admitted_at = transaction_timestamp()
                WHERE {AdmissionKey} AND binding.attempt_id = @attemptId AND binding.withdrawn_at IS NULL
                  AND binding.input_revision = coalesce((SELECT input_revision FROM previous_admission), @InputRevision)
                """, Parameters(batchId), transaction, cancellationToken: token));
            if (linked != 1)
                throw new InvalidOperationException("Le rattachement de la publication a changé.");
        }
    }
}
