using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalPositionFactReads
{
    public static async Task AttachAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<CanonicalReads.PositionDetail> positions, CancellationToken token)
    {
        if (positions.Count == 0)
            return;

        var ids = positions.Select(position => position.EvidenceId).Distinct().ToArray();
        // Keep revoked candidates in the lookup so that the surviving function keeps its fact identifier.
        var supported = (await connection.QueryAsync<long>(new CommandDefinition("""
            SELECT DISTINCT claim_observation_id
            FROM knowledge.identity_candidate
            WHERE claim_observation_id = ANY(@ids) AND (method, rule_version) = ('nominal_document', 2)
            """, new { ids }, transaction, commandTimeout: 2, cancellationToken: token))).ToArray();
        if (supported.Length == 0)
            return;

        using var rows = await connection.QueryMultipleAsync(new CommandDefinition(Facts, new { ids = supported }, transaction,
            commandTimeout: 2, cancellationToken: token));
        var factIds = (await rows.ReadAsync<FactKey>()).ToDictionary(row => row.EvidenceId, row => row.FactId);
        var evidence = (await rows.ReadAsync<Evidence>()).ToLookup(row => row.PositionEvidenceId);

        for (var index = 0; index < positions.Count; index++)
        {
            var position = positions[index];
            positions[index] = position with
            {
                FactId = factIds.TryGetValue(position.EvidenceId, out var factId) ? factId : null,
                FactEvidence = evidence.Contains(position.EvidenceId) ? evidence[position.EvidenceId].ToArray() : null
            };
        }
    }

    private sealed record FactKey(long EvidenceId, long FactId);

    internal sealed record Evidence([property: JsonIgnore] long PositionEvidenceId, string Kind, string EffectiveOn, string Source, long Revision,
        string AssertionKind, string ObservationKey, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string License, Array OtherReferences);

    private const string Facts = """
        SELECT edge.observation_id AS EvidenceId, min(edge.edge_id) AS FactId
        FROM read_model.graph_edge AS edge
        WHERE edge.observation_id = ANY(@ids) AND edge.fact_kind = 'position'
          AND read_model.ordinary_graph_edge_is_public(edge)
        GROUP BY edge.observation_id;

        SELECT position.id AS PositionEvidenceId, support.kind AS Kind, support.effective_on::text AS EffectiveOn,
               batch.source, batch.revision, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.license, proof.document_references AS OtherReferences
        FROM unnest(@ids::bigint[]) AS position(id)
        CROSS JOIN LATERAL read_model.position_fact_evidence_at(position.id) AS support
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = support.supporting_observation_id LIMIT 1
        ) AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        JOIN knowledge.source_projection AS published ON published.source = batch.source
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        WHERE batch.publication_scope = '' AND batch.revision <= published.revision
        ORDER BY position.id, support.effective_on, support.supporting_observation_id;
        """;
}
