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

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken), token, claim,
            supportingEvidence: new EvidenceCatalogueReference(input.CatalogueObservationId, claim.RequestKey, input.OpinionOn),
            analysisProposal: new AnalysisProposal(attemptId, claim, input, responseJson));
    }

    private sealed record EvidenceCatalogueReference(long ObservationId, string RequestKey, DateOnly OpinionOn);

    private const string EvidenceIsCurrent = """
        SELECT EXISTS (
            SELECT FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.id = @ObservationId AND proof.external_id = @RequestKey
              AND opinion.reference_url = @Url AND opinion.opinion_on = @OpinionOn
        )
        """;

    private sealed record ProposalBindingState(bool Withdrawn, bool ResponseCurrent, Guid? BoundBatchId, long? BoundRevision,
        Guid? ReusableBatchId, long? ReusableRevision);

    private sealed class AnalysisProposal(Guid attemptId, EnrichmentClaim claim, DocumentAnalysisInput input,
        string responseJson)
    {
        private const string BindingKey = """
            (binding.attempt_id, binding.catalogue_observation_id, binding.kind, binding.request_key, binding.input_revision,
             binding.documentary_generation, binding.document_sha256, binding.document_version) =
            (@attemptId, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision,
             @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
            """;

        private object Parameters(Guid? batchId = null) => new
        {
            attemptId, claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
            input.CatalogueObservationId, input.DocumentSha256, input.DocumentVersion, responseJson, batchId
        };

        public Task<ProposalBindingState?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            CancellationToken token) => connection.QuerySingleOrDefaultAsync<ProposalBindingState>(new CommandDefinition($"""
            WITH locked AS MATERIALIZED (
                SELECT binding.withdrawn_at, coalesce(binding.proposal_batch_id, binding.admitted_batch_id) AS batch_id
                FROM knowledge.document_analysis_binding AS binding
                WHERE {BindingKey}
                FOR NO KEY UPDATE OF binding
            )
            SELECT (locked.withdrawn_at IS NOT NULL OR knowledge.hatvp_analysis_withdrawn(
                @CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256, @attemptId)) AS "Withdrawn",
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
            ) AS reusable ON locked.batch_id IS NULL
            """, Parameters(), transaction, cancellationToken: token));

        public async Task LinkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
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
    }
}
