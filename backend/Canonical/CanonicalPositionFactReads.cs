using System.Globalization;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalPositionFactReads
{
    public static async Task AttachAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<CanonicalReads.PositionDetail> positions, CancellationToken token, IReadOnlySet<long>? sectorProofs = null)
    {
        if (positions.Count == 0)
            return;

        var ids = positions.Select(position => position.EvidenceId).Distinct().ToArray();
        var candidates = (await connection.QueryAsync<FactCandidate>(Command(Candidates, ids, transaction, token))).AsList();
        if (candidates.Count == 0)
            return;

        var appointments = candidates.Where(candidate => candidate.Kind == "appointment").Select(candidate => candidate.EvidenceId).ToArray();
        var mandates = candidates.Where(candidate => candidate.MandateBatchId.HasValue).ToArray();
        var factIds = (await connection.QueryAsync<FactKey>(Command(FactKeys,
            candidates.Select(candidate => candidate.EvidenceId).Distinct().ToArray(), transaction, token)))
            .ToDictionary(row => row.EvidenceId, row => row.FactId);
        var appointmentEvidence = appointments.Length == 0 ? [] :
            await connection.QueryAsync<Evidence>(Command(AppointmentEvidence, appointments, transaction, token));
        var mandateEvidence = mandates.Length == 0 ? [] : await CanonicalBodaccReads.ReadAsync(connection,
            CanonicalBodaccReads.ForPositionBatches, new
            {
                ids = mandates.Select(candidate => candidate.EvidenceId).ToArray(),
                batchIds = mandates.Select(candidate => candidate.MandateBatchId.GetValueOrDefault()).ToArray()
            }, transaction, token);
        var evidence = appointmentEvidence.Concat(mandateEvidence.SelectMany(mandate => mandate.Notices.Select(notice => new Evidence(
            mandate.PositionEvidenceId, "corporate_mandate", null, mandate.Source, mandate.Revision,
            notice.Nature == "official-act" ? "official_decision" : "official_record", null, notice.Locator,
            notice.Producer, notice.Document, notice.DocumentUrl, notice.DocumentKey, notice.EvidenceId, notice.License,
            Array.Empty<string>(), notice.RecordUrl, notice.PublishedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            notice.CollectedAt, notice.Nature))))
            .ToLookup(row => row.PositionEvidenceId);
        var noticesByPosition = mandateEvidence.ToDictionary(mandate => mandate.PositionEvidenceId, mandate => mandate.Notices);

        for (var index = 0; index < positions.Count; index++)
        {
            var position = positions[index];
            positions[index] = position with
            {
                FactId = factIds.TryGetValue(position.EvidenceId, out var factId) ? factId : null,
                FactEvidence = evidence.Contains(position.EvidenceId) ? evidence[position.EvidenceId].ToArray() : null,
                SectorEvidence = sectorProofs?.Contains(position.EvidenceId) == true
                    ? noticesByPosition.GetValueOrDefault(position.EvidenceId) : position.SectorEvidence
            };
        }
    }

    private static CommandDefinition Command(string sql, long[] ids, NpgsqlTransaction transaction, CancellationToken token) =>
        new(sql, new { ids }, transaction, commandTimeout: 2, cancellationToken: token);

    private sealed record FactCandidate(long EvidenceId, string Kind, Guid? MandateBatchId);
    private sealed record FactKey(long EvidenceId, long FactId);

    internal sealed record Evidence([property: JsonIgnore] long PositionEvidenceId, string Kind, string? EffectiveOn,
        string Source, long Revision, string AssertionKind, string? ObservationKey, string Locator, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string License, Array OtherReferences,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecordUrl,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishedOn,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? CollectedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Nature);

    private const string Candidates = """
        -- Both types keep their fact identifiers when the supporting proof is withdrawn.
        SELECT DISTINCT claim_observation_id AS EvidenceId, 'appointment' AS Kind, NULL::uuid AS MandateBatchId
        FROM knowledge.identity_candidate
        WHERE claim_observation_id = ANY(@ids) AND (method, rule_version) = ('nominal_document', 2)
        UNION ALL
        SELECT position.observation_id, 'corporate_mandate', mandate.batch_id
        FROM read_model.projected_position AS position
        JOIN ingestion.source_scope AS checked ON (checked.source, checked.scope) = ('bodacc', position.external_id)
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (checked.source, checked.revision)
        LEFT JOIN ingestion.bodacc_mandate_check AS mandate ON mandate.batch_id = batch.id AND mandate.outcome = 'confirmed'
        WHERE position.observation_id = ANY(@ids) AND position.source = 'hatvp';
        """;

    private const string FactKeys = """
        SELECT edge.observation_id AS EvidenceId, min(edge.edge_id) AS FactId
        FROM read_model.graph_edge AS edge
        WHERE edge.observation_id = ANY(@ids) AND edge.fact_kind = 'position'
          AND read_model.ordinary_graph_edge_is_public(edge)
        GROUP BY edge.observation_id;
        """;

    private const string AppointmentEvidence = """
        SELECT position.id AS PositionEvidenceId, support.kind AS Kind, support.effective_on::text AS EffectiveOn,
               batch.source, batch.revision, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.license, proof.document_references AS OtherReferences,
               NULL::text AS RecordUrl, NULL::text AS PublishedOn, NULL::timestamptz AS CollectedAt, NULL::text AS Nature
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
