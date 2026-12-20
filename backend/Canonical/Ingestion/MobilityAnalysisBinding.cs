using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityAnalysisBinding(long CatalogueObservationId, string DocumentSha256, string DocumentVersion)
    : IAnalysisBinding
{
    public async Task<bool> IsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EnrichmentClaim claim, CancellationToken token)
    {
        await SnapshotStore.LockSourceAsync(connection, transaction, EthicsConnector.Source, token);
        await SnapshotStore.LockSourceAsync(connection, transaction, claim.Kind, token);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM read_model.prevention_proof proof
                JOIN ingestion.ethics_opinion_observation e ON e.observation_id = proof.id
                JOIN ingestion.batch b ON b.id = e.batch_id
                JOIN ingestion.source active ON (active.key, active.revision) = (b.source, b.revision)
                WHERE (proof.source, proof.external_id, proof.id, b.revision) =
                    ('ethics', @RequestKey, @CatalogueObservationId, @InputRevision)
                  AND NOT knowledge.hatvp_analysis_withdrawn(proof.id, @RequestKey, @DocumentVersion, @DocumentSha256, NULL)
            )
            """, new { claim.RequestKey, claim.InputRevision, CatalogueObservationId, DocumentVersion, DocumentSha256 },
            transaction, cancellationToken: token));
    }

    public Task<bool> BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        Guid attemptId, CancellationToken token) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            INSERT INTO knowledge.document_analysis_binding AS b (attempt_id, catalogue_observation_id, kind,
                request_key, input_revision, documentary_generation, document_sha256, document_version)
            SELECT @attemptId, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                @DocumentSha256, @DocumentVersion
            WHERE NOT knowledge.hatvp_analysis_withdrawn(@CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256, @attemptId)
            ON CONFLICT ON CONSTRAINT document_analysis_binding_identity DO UPDATE SET bound_at = b.bound_at
                WHERE b.withdrawn_at IS NULL
            RETURNING true
            """, new
        {
            attemptId,
            CatalogueObservationId,
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            DocumentSha256,
            DocumentVersion
        }, transaction, cancellationToken: token));

    internal async Task<string?> SubmitAsync(NpgsqlDataSource dataSource, EnrichmentClaim claim,
        DocumentAnalysisAttempt attempt, DocumentAnalysisStore store, LunaResponses luna, Func<bool> permitted,
        CancellationToken token)
    {
        Task<string?>? submission = null;
        await using (var db = await dataSource.OpenConnectionAsync(token))
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            // Serialize the start of the transfer with withdrawals. Release the locks before waiting for the response.
            if (await IsAvailableAsync(db, tx, claim, token) &&
                await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token) &&
                await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT true
                    FROM knowledge.document_analysis_binding b
                    JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                    WHERE (b.attempt_id, b.catalogue_observation_id, b.kind, b.request_key, b.input_revision,
                           b.documentary_generation, b.document_sha256, b.document_version) =
                        (@Id, @CatalogueObservationId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                         @DocumentSha256, @DocumentVersion)
                      AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL AND a.request_json = @RequestJson
                      AND a.status = 'submission_started' AND a.origin_lease_token = @LeaseToken
                      AND NOT knowledge.hatvp_analysis_withdrawn(b.catalogue_observation_id, b.request_key,
                          b.document_version, b.document_sha256, a.id)
                    FOR SHARE OF b, a
                    """, new
                {
                    attempt.Id,
                    CatalogueObservationId,
                    claim.Kind,
                    claim.RequestKey,
                    claim.InputRevision,
                    claim.DocumentaryGeneration,
                    DocumentSha256,
                    DocumentVersion,
                    attempt.RequestJson,
                    claim.LeaseToken
                },
                    tx, cancellationToken: token)) && permitted())
            {
                submission = luna.SubmitAsync(claim, attempt, store, token);
            }
        }
        if (submission is not null)
            return await submission;
        await store.RejectAsync(claim, attempt.Id, "transfer-pending", DateTimeOffset.UtcNow.AddMinutes(15), token);
        return "transfer-pending";
    }
}
