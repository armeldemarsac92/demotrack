using System.Globalization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record BodaccAnalysisAdmission(Guid AttemptId, DocumentAnalysisInput Input, string ResponseJson);

internal static class BodaccMandateStaging
{
    public static Task<bool> HasConfirmedCheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long positionObservationId, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (
            SELECT FROM ingestion.current_hatvp_bodacc_position AS position
            JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('bodacc', position.position_key)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (scope.source, scope.scope, scope.revision)
            JOIN ingestion.bodacc_mandate_check AS recorded ON recorded.batch_id = batch.id
            WHERE position.position_observation_id = @positionObservationId AND recorded.request_hash = position.request_hash
              AND recorded.outcome = 'confirmed'
        )
        """, new { positionObservationId }, transaction, cancellationToken: token));

    public static Task<bool> HasWithdrawnNoticeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BiographyOrganizationAttestation attestation, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
        SELECT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
              AND ((withdrawal.scope = 'document' AND withdrawal.external_id = ANY(@ids))
                OR (withdrawal.scope = 'observation' AND withdrawal.external_id = ANY(@versions)))
        )
        """, new
        {
            ids = attestation.Sources.Select(proof => proof.Document.ExternalId).ToArray(),
            versions = attestation.Sources.Select(proof => proof.Document.Id).ToArray()
        }, transaction, cancellationToken: token));

    public static async Task<bool> IsCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long positionObservationId, CancellationToken token)
    {
        // Keep the accepted HATVP batch and its withdrawals fixed until the BODACC batch commits.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT revision FROM ingestion.source WHERE key = 'hatvp' FOR SHARE",
            transaction: transaction, cancellationToken: token));
        return await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.current_hatvp_bodacc_position WHERE position_observation_id = @positionObservationId
            )
            """, new { positionObservationId }, transaction, cancellationToken: token));
    }

    public static async Task<int> PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        string positionKey, BodaccMandateCollection result, CancellationToken token)
    {
        var attestation = result.Attestation;
        if (result.PositionObservationId is not { } positionObservationId ||
            (result.Outcome == "confirmed") != (attestation is not null) ||
            (attestation is not null && (!EntrepriseConnector.IsSiren(attestation.Siren) ||
                attestation.Sources is not [var first, var second] ||
                first.Document.ExternalId == second.Document.ExternalId ||
                first.Document.PublishedAt is null || second.Document.PublishedAt is null ||
                first.Document.PublishedAt == second.Document.PublishedAt)))
        {
            throw new InvalidDataException("Le contrôle BODACC ne correspond pas à une position et à ses preuves.");
        }

        var inserted = await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.bodacc_mandate_check (batch_id, position_observation_id, collected_at, outcome, siren, request_hash)
            SELECT batch.id, position.position_observation_id, @collectedAt, @Outcome, @siren, position.request_hash
            FROM ingestion.batch AS batch
            JOIN ingestion.current_hatvp_bodacc_position AS position ON position.position_key = batch.publication_scope
            WHERE batch.id = @batchId AND batch.source = 'bodacc' AND batch.publication_scope = @positionKey
              AND position.position_observation_id = @positionObservationId
            """, new { batchId, positionKey, positionObservationId, collectedAt = result.CollectedAt.ToUniversalTime(),
                result.Outcome, siren = attestation?.Siren }, transaction, cancellationToken: token));
        if (inserted != 1)
        {
            throw new InvalidDataException("Le lot BODACC ne correspond pas à la position HATVP active.");
        }

        if (attestation is not null)
        {
            for (var index = 0; index < attestation.Sources.Length; index++)
            {
                var proof = attestation.Sources[index];
                var document = proof.Document;
                await connection.ExecuteAsync(new CommandDefinition("""
                    WITH notice AS (
                        INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                                                        collected_at, published_on, sha256)
                        VALUES ('bodacc', @ExternalId, @Id, @Producer, @Title, @Url, @License, @collectedAt, @publishedOn, @Sha256)
                        ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
                        RETURNING id
                    )
                    INSERT INTO ingestion.bodacc_mandate_notice (batch_id, ordinal, document_id, locator, nature, record_url,
                                                                verified_facts)
                    SELECT @batchId, @ordinal, id, @Locator, @Nature, @RecordUrl, @VerifiedFactsJson FROM notice
                    """, new { batchId, ordinal = (short)(index + 1), proof.Locator, proof.Nature, proof.RecordUrl, proof.VerifiedFactsJson,
                        document.ExternalId, document.Id, document.Producer, document.Title, document.Url, document.License,
                        document.Sha256, collectedAt = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture)
                            .ToUniversalTime(),
                        publishedOn = DateOnly.ParseExact(document.PublishedAt!, "yyyy-MM-dd", CultureInfo.InvariantCulture) },
                    transaction, cancellationToken: token));
            }
        }

        return inserted;
    }
}
