using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class JointDocumentBinding(string source, DocumentApproval current, DocumentApproval[] historical,
    long[] observations) : IAnalysisBinding
{
    public long[] ObservationIds => observations;

    public Task<bool> IsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        CancellationToken token) => claim.InputRevision == current.DocumentId
        ? IsAvailableAsync(connection, transaction, token) : Task.FromResult(false);

    internal async Task<bool> IsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        if (historical.Length == 0 || historical.Length != observations.Length)
            return false;

        await SnapshotStore.LockSourceAsync(connection, transaction, source, token);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.available_document_reading d
                WHERE (d.source, d.id, d.sha256, d.input_sha256) = (@source, @DocumentId, @Sha256, @InputSha256)
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
            ) AND (
                SELECT count(*) = cardinality(@observations)
                FROM unnest(@documents, @hashes, @inputs, @observations) supplied(document_id, sha256, input_sha256, observation_id)
                JOIN ingestion.available_document_reading d ON (d.id, d.sha256, d.input_sha256) =
                    (supplied.document_id, supplied.sha256, supplied.input_sha256)
                JOIN ingestion.observation_document link ON (link.observation_id, link.document_id) = (supplied.observation_id, d.id)
                JOIN ingestion.public_observation proof ON proof.id = link.observation_id
                JOIN ingestion.batch b ON b.id = proof.batch_id
                WHERE d.source = @source AND b.source = @source
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
            )
            """, new
        {
            source,
            current.DocumentId,
            current.Sha256,
            current.InputSha256,
            documents = historical.Select(d => d.DocumentId).ToArray(),
            hashes = historical.Select(d => d.Sha256).ToArray(),
            inputs = historical.Select(d => d.InputSha256).ToArray(),
            observations
        }, transaction, cancellationToken: token));
    }

    public async Task<bool> BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EnrichmentClaim claim,
        Guid attemptId, CancellationToken token)
    {
        if (!await IsAvailableAsync(connection, transaction, claim, token))
            return false;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.document_analysis_dependency (attempt_id, source, document_id, observation_id)
            SELECT @attemptId, @source, @DocumentId, NULL::bigint
            UNION ALL
            SELECT @attemptId, @source, document_id, observation_id
            FROM unnest(@documents, @observations) supplied(document_id, observation_id)
            ON CONFLICT DO NOTHING
            """, new
        {
            attemptId,
            source,
            current.DocumentId,
            documents = historical.Select(d => d.DocumentId).ToArray(),
            observations
        }, transaction, cancellationToken: token));
        return true;
    }
}
