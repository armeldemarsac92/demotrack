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
        long catalogueObservationId, DateOnly opinionOn, CancellationToken token, Guid? analysisAttemptId = null)
    {
        if (snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, supportingEvidence: new EvidenceCatalogueReference(catalogueObservationId, opinionOn, analysisAttemptId));
    }

    private sealed record EvidenceCatalogueReference(long ObservationId, DateOnly OpinionOn, Guid? AnalysisAttemptId);

    private static Task<bool> IsAnalysisCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid attemptId, EvidenceCatalogueReference support, EnrichmentClaim claim, ObservationDocument document,
        CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (
            SELECT FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS analysis ON analysis.id = binding.attempt_id
            WHERE binding.attempt_id = @attemptId AND binding.catalogue_observation_id = @ObservationId
              AND (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation,
                  binding.document_sha256, binding.document_version) =
                  (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @Sha256, @Version)
              AND binding.withdrawn_at IS NULL AND analysis.payload_redacted_at IS NULL
              AND analysis.status = 'response_received' AND analysis.validation_outcome = 'observations'
              AND NOT knowledge.hatvp_analysis_withdrawn(@ObservationId, @RequestKey, @Version, @Sha256)
        )
        """, new
        {
            attemptId,
            support.ObservationId,
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            document.Sha256,
            document.Version
        }, transaction, cancellationToken: token));

    private static Task<bool> RecordAnalysisAdmissionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid attemptId, Guid batchId, EvidenceCatalogueReference support, EnrichmentClaim claim,
        ObservationDocument document, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
        WITH current_batch AS (
            SELECT batch.id FROM ingestion.source_scope AS scope
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                                             (scope.source, scope.scope, scope.revision)
            JOIN ingestion.document AS edition ON edition.id = batch.document_id
            WHERE scope.source = @Kind AND scope.scope = @RequestKey AND batch.id = @batchId
              AND batch.contract_version = @ContractVersion
              AND (edition.external_id, edition.url, edition.sha256) = (@ExternalId, @Url, @Sha256)
              AND edition.version IN (@Version, @Version || ':capture:' || batch.revision)
        ), bindings AS (
            SELECT attempt_id, input_revision, admitted_batch_id
            FROM knowledge.document_analysis_binding
            WHERE (catalogue_observation_id, kind, request_key, documentary_generation, document_sha256, document_version) =
                  (@ObservationId, @Kind, @RequestKey, @DocumentaryGeneration, @Sha256, @Version)
              AND withdrawn_at IS NULL
        ), target AS (
            SELECT input_revision FROM bindings
            WHERE attempt_id = @attemptId AND (input_revision = @InputRevision OR admitted_batch_id IS NOT NULL)
            ORDER BY (admitted_batch_id IS NOT NULL) DESC LIMIT 1
        ), recorded AS (
            UPDATE knowledge.document_analysis_binding AS binding
            SET admitted_batch_id = current_batch.id,
                admitted_at = CASE WHEN binding.admitted_batch_id = current_batch.id THEN binding.admitted_at
                                   ELSE statement_timestamp() END
            FROM current_batch, target
            WHERE (binding.attempt_id, binding.catalogue_observation_id, binding.kind, binding.request_key,
                   binding.input_revision, binding.documentary_generation, binding.document_sha256, binding.document_version) =
                  (@attemptId, @ObservationId, @Kind, @RequestKey, target.input_revision,
                   @DocumentaryGeneration, @Sha256, @Version)
              AND NOT EXISTS (SELECT FROM bindings WHERE admitted_batch_id IS NOT NULL AND attempt_id <> @attemptId)
            RETURNING binding.attempt_id
        )
        SELECT EXISTS (SELECT FROM recorded) OR EXISTS (
            SELECT FROM bindings JOIN current_batch ON current_batch.id = bindings.admitted_batch_id)
        """, new
        {
            attemptId,
            batchId,
            support.ObservationId,
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            document.ExternalId,
            document.Url,
            document.Sha256,
            document.Version,
            ObservationSnapshot.ContractVersion
        }, transaction, cancellationToken: token));

    private const string EvidenceIsCurrent = """
        SELECT EXISTS (
            SELECT FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.id = @ObservationId AND proof.external_id = @scope
              AND opinion.reference_url = @Url AND opinion.opinion_on = @OpinionOn
        )
        """;
}
