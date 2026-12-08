using Dapper;

namespace Demotrack.Canonical.Ingestion;

internal sealed partial class SnapshotStore
{
    public Task<SnapshotResult> AcceptEvidenceAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        long catalogueObservationId, DateOnly opinionOn, CancellationToken token)
    {
        if (snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, async (connection, transaction, id, previous, cancellationToken) =>
        {
            var isCurrent = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM read_model.prevention_proof AS proof
                    JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
                    WHERE proof.id = @catalogueObservationId AND proof.external_id = @key
                      AND opinion.reference_url = @Url AND opinion.opinion_on = @opinionOn
                )
                """, new { catalogueObservationId, key = claim.RequestKey, snapshot.Document.Url, opinionOn },
                transaction, cancellationToken: cancellationToken));
            if (!isCurrent)
                throw new InvalidDataException("La référence a changé depuis la lecture du catalogue.");

            return await WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken);
        }, token, claim);
    }
}
