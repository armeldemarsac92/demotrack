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

    internal sealed class BatchAttempt
    {
        public required Guid Id { get; init; }
        public required string RequestKey { get; init; }
        public required string Sha256 { get; init; }
        public required byte[] Fingerprint { get; init; }
        public required string Destination { get; init; }
        public required string Contract { get; init; }
        public required string ReuseKey { get; init; }
        public required string Request { get; init; }
        public required string Producer { get; init; }
        public required string License { get; init; }
        public required string[] FirstKeys { get; init; }

        public override string ToString() => nameof(BatchAttempt);
    }

    internal static DocumentBatchSource BatchSource(IConfiguration configuration) => new(EthicsConnector.Source,
        () => configuration.GetValue("Sync:Enabled", true) && configuration.GetValue("Canonical:Enrichment:Enabled", true) &&
            configuration.GetValue($"Sync:Sources:{EthicsConnector.Source}", true) &&
            configuration.GetValue($"Sync:Sources:{HatvpMobilityOpinionEnrichment.Kind}", true),
        (_, _, _) => Task.FromResult(new HashSet<long>()), (_, _) => Task.FromResult<SnapshotResult?>(null))
    {
        AdditionalSourceLock = HatvpMobilityOpinionEnrichment.Kind,
        AllowedAttempts = (db, attempts, token) => AllowedAsync(db, attempts, configuration, token)
    };

    private static async Task<HashSet<Guid>> AllowedAsync(NpgsqlConnection db, Guid[] attempts,
        IConfiguration configuration, CancellationToken token)
    {
        var bindings = await db.QueryAsync<BatchAttempt>(new CommandDefinition("""
            SELECT a.id, b.request_key AS "RequestKey", b.document_sha256 AS "Sha256", q.documentary_input AS "Fingerprint",
                   a.batch_project_id AS "Destination", a.contract_version AS "Contract", a.reuse_key AS "ReuseKey",
                   a.request_json AS "Request", catalogue.producer, catalogue.license,
                   ARRAY(SELECT witness_attempt.reuse_key FROM knowledge.document_analysis_binding witness
                       JOIN knowledge.document_analysis_attempt witness_attempt ON witness_attempt.id = witness.attempt_id
                       WHERE (witness.kind, witness.request_key, witness.input_revision, witness.documentary_generation,
                              witness.catalogue_observation_id, witness.document_sha256, witness.document_version) =
                           (b.kind, b.request_key, b.input_revision, b.documentary_generation,
                            b.catalogue_observation_id, b.document_sha256, b.document_version)
                         AND witness_attempt.contract_version = @FirstContract AND witness_attempt.status = 'response_received'
                         AND witness_attempt.response_json IS NOT NULL AND witness_attempt.payload_redacted_at IS NULL
                         AND witness.withdrawn_at IS NULL AND NOT knowledge.hatvp_analysis_withdrawn(witness.catalogue_observation_id,
                             witness.request_key, witness.document_version, witness.document_sha256, witness_attempt.id)) AS "FirstKeys"
            FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN knowledge.enrichment_request q ON (q.kind, q.request_key, q.input_revision, q.documentary_generation, q.continuation) =
                (b.kind, b.request_key, b.input_revision, b.documentary_generation, b.attempt_id::text)
            JOIN read_model.prevention_proof proof ON (proof.source, proof.external_id, proof.id) =
                (@Source, b.request_key, b.catalogue_observation_id)
            JOIN ingestion.ethics_opinion_observation e ON e.observation_id = proof.id
            JOIN ingestion.batch origin ON (origin.id, origin.revision) = (e.batch_id, b.input_revision)
            JOIN ingestion.source active ON (active.key, active.revision) = (origin.source, origin.revision)
            JOIN ingestion.document catalogue ON catalogue.id = proof.document_id
            WHERE b.kind = @Kind AND a.id = ANY(@attempts) AND b.withdrawn_at IS NULL
              AND a.payload_redacted_at IS NULL AND a.request_json IS NOT NULL AND a.batch_project_id IS NOT NULL
              AND q.documentary_input IS NOT NULL AND proof.assertion_kind = 'official_record'
              AND e.reference_url = ANY(proof.document_references)
              AND NOT knowledge.hatvp_analysis_withdrawn(b.catalogue_observation_id, b.request_key,
                  b.document_version, b.document_sha256, a.id)
            """, new { attempts, Kind = HatvpMobilityOpinionEnrichment.Kind, EthicsConnector.Source, MobilityReadingInstructions.FirstContract },
            cancellationToken: token));
        return bindings.Where(binding => MobilityOpinionReading.AllowsBatchAttempt(configuration, binding)).Select(binding => binding.Id).ToHashSet();
    }
}
