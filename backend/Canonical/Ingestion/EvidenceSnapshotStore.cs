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
            token, claim, supportingEvidence: new EvidenceCatalogueReference(catalogueObservationId, opinionOn));
    }

    private sealed record EvidenceCatalogueReference(long ObservationId, DateOnly OpinionOn);

    private const string EvidenceIsCurrent = """
        SELECT EXISTS (
            SELECT FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.id = @ObservationId AND proof.external_id = @scope
              AND opinion.reference_url = @Url AND opinion.opinion_on = @OpinionOn
        )
        """;
}
