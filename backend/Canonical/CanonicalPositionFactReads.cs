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
        var corroborationRequests = positions.Where(position => position.PositionKind is "ministerial_cabinet" or "elected_mandate")
            .Select(position => (position.EvidenceId, position.PositionKind)).Distinct().ToArray();
        var corroboratingEvidence = corroborationRequests.Length == 0 ? [] :
            await connection.QueryAsync<CorroborationMember, Evidence, (CorroborationMember Member, Evidence Proof)>(
                new CommandDefinition(CorroborationEvidence, new
                {
                    ids = corroborationRequests.Select(position => position.EvidenceId).ToArray(),
                    kinds = corroborationRequests.Select(position => position.PositionKind).ToArray()
                }, transaction, commandTimeout: 2, cancellationToken: token), (member, proof) => (member, proof),
                splitOn: "PositionEvidenceId");
        var corroboration = corroboratingEvidence.ToLookup(row => row.Member.RequestedObservationId);
        var candidates = (await connection.QueryAsync<FactCandidate>(Command(Candidates,
            ids.Concat(corroboratingEvidence.Select(row => row.Member.MemberObservationId)).Distinct().ToArray(),
            transaction, token))).AsList();
        if (candidates.Count == 0 && corroboration.Count == 0)
            return;

        var appointments = candidates.Where(candidate => candidate.Kind == "appointment").Select(candidate => candidate.EvidenceId).ToArray();
        var mandates = candidates.Where(candidate => candidate.MandateBatchId.HasValue).ToArray();
        var fallbackIds = candidates.Select(candidate => candidate.EvidenceId)
            .Where(id => !corroboration.Contains(id)).Intersect(ids).ToArray();
        var fallbackFacts = fallbackIds.Length == 0 ? [] :
            await connection.QueryAsync<FactKey>(Command(FactKeys, fallbackIds, transaction, token));
        var factIds = fallbackFacts
            .ToDictionary(row => row.EvidenceId, row => row.FactId);
        var appointmentEvidence = appointments.Length == 0 ? [] :
            await connection.QueryAsync<Evidence>(Command(AppointmentEvidence, appointments, transaction, token));
        var appointmentsByPosition = appointmentEvidence.ToLookup(row => row.PositionEvidenceId);
        var mandateEvidence = mandates.Length == 0 ? [] : await CanonicalBodaccReads.ReadAsync(connection,
            CanonicalBodaccReads.ForPositionBatches, new
            {
                ids = mandates.Select(candidate => candidate.EvidenceId).ToArray(),
                batchIds = mandates.Select(candidate => candidate.MandateBatchId.GetValueOrDefault()).ToArray()
            }, transaction, token);
        var noticesByPosition = mandateEvidence.ToDictionary(mandate => mandate.PositionEvidenceId, mandate => mandate.Notices);
        var mandateOrganizations = new Dictionary<long, CanonicalReads.CorporateMandateOrganization>();
        foreach (var mandate in mandates)
        {
            if (mandate is { LegalUnitId: { } unitId, LegalUnitName: { } unitName, Siren: { } siren }
                && noticesByPosition.ContainsKey(mandate.EvidenceId))
                mandateOrganizations.Add(mandate.EvidenceId, new(unitId, unitName, siren));
        }

        var registryEvidence = mandateOrganizations.Count == 0 ? [] : await connection.QueryAsync<Evidence>(
            Command(CorporateRegistryEvidence, mandateOrganizations.Keys.ToArray(), transaction, token));
        var corporateEvidence = mandateEvidence.SelectMany(mandate => mandate.Notices.Select(notice => new Evidence(
            mandate.PositionEvidenceId, "corporate_mandate", null, mandate.Source, mandate.Revision,
            notice.Nature == "official-act" ? "official_decision" : "official_record", null, notice.Locator,
            notice.Producer, notice.Document, notice.DocumentUrl, notice.DocumentKey, notice.EvidenceId, notice.License,
            Array.Empty<string>(), notice.RecordUrl, notice.PublishedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            notice.CollectedAt, notice.Nature, null)))
            .Concat(registryEvidence).ToLookup(row => row.PositionEvidenceId);

        for (var index = 0; index < positions.Count; index++)
        {
            var position = positions[index];
            var members = corroboration[position.EvidenceId];
            var appointmentProofs = corroboration.Contains(position.EvidenceId)
                ? members.SelectMany(row => appointmentsByPosition[row.Member.MemberObservationId])
                    .OrderBy(proof => proof.EffectiveOn).DistinctBy(proof => (proof.Source, proof.Revision, proof.ObservationKey))
                : appointmentsByPosition[position.EvidenceId];
            var proofs = appointmentProofs.Concat(corporateEvidence[position.EvidenceId])
                .Concat(members.Where(row => row.Member.MemberObservationId != position.EvidenceId).Select(row => row.Proof))
                .ToArray();
            positions[index] = position with
            {
                FactId = members.FirstOrDefault().Member?.FactId
                    ?? (factIds.TryGetValue(position.EvidenceId, out var factId) ? factId : null),
                FactEvidence = proofs.Length == 0 ? null : proofs,
                CorporateMandateOrganization = mandateOrganizations.GetValueOrDefault(position.EvidenceId),
                SectorEvidence = sectorProofs?.Contains(position.EvidenceId) == true
                    ? noticesByPosition.GetValueOrDefault(position.EvidenceId) : position.SectorEvidence
            };
        }
    }

    private static CommandDefinition Command(string sql, long[] ids, NpgsqlTransaction transaction, CancellationToken token) =>
        new(sql, new { ids }, transaction, commandTimeout: 2, cancellationToken: token);

    private sealed record FactCandidate(long EvidenceId, string Kind, Guid? MandateBatchId,
        Guid? LegalUnitId, string? LegalUnitName, string? Siren);
    private sealed record FactKey(long EvidenceId, long FactId);
    private sealed record CorroborationMember(long RequestedObservationId, long FactId, long MemberObservationId);

    internal sealed record Evidence([property: JsonIgnore] long PositionEvidenceId, string Kind, string? EffectiveOn,
        string Source, long Revision, string AssertionKind, string? ObservationKey, string Locator, string Producer,
        string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string License, Array OtherReferences,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecordUrl,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishedOn,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? CollectedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Nature,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObservedOn);

    private const string CorroborationEvidence = """
        SELECT request.id AS RequestedObservationId, member.fact_id AS FactId,
               member.evidence_observation_id AS MemberObservationId,
               request.id AS PositionEvidenceId, 'corroborating_position' AS Kind,
               NULL::text AS EffectiveOn, batch.source, batch.revision, proof.assertion_kind AS AssertionKind,
               proof.external_id AS ObservationKey, proof.locator, document.producer, document.title AS Document,
               document.url AS DocumentUrl, document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.license, proof.document_references AS OtherReferences, NULL::text AS RecordUrl,
               coalesce(position.source_published_on, document.published_on)::text AS PublishedOn,
               document.collected_at AS CollectedAt, NULL::text AS Nature, proof.observed_on::text AS ObservedOn
        FROM unnest(@ids::bigint[], @kinds::text[]) AS request(id, kind)
        CROSS JOIN LATERAL read_model.current_position_corroboration(request.id, request.kind) AS member
        JOIN ingestion.position_observation AS position ON position.observation_id = member.evidence_observation_id
        JOIN ingestion.observation AS proof ON proof.id = position.observation_id
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        ORDER BY request.id, member.evidence_observation_id;
        """;

    private const string Candidates = """
        -- Keep the ordinary fact identifier when supporting proof is withdrawn.
        SELECT DISTINCT claim_observation_id AS EvidenceId, 'appointment' AS Kind, NULL::uuid AS MandateBatchId,
               NULL::uuid AS LegalUnitId, NULL::text AS LegalUnitName, NULL::text AS Siren
        FROM knowledge.identity_candidate
        WHERE claim_observation_id = ANY(@ids) AND (method, rule_version) = ('nominal_document', 2)
        UNION ALL
        SELECT term.observation_id, 'elected_mandate', NULL::uuid, NULL::uuid, NULL::text, NULL::text
        FROM ingestion.position_observation AS term
        WHERE term.observation_id = ANY(@ids) AND term.position_kind = 'elected_mandate'
          AND EXISTS (
              SELECT FROM knowledge.official_public_affiliation_by_id(term.observation_id) AS affiliation
              WHERE affiliation.elected_mandate
          )
        UNION ALL
        SELECT position.observation_id, 'corporate_mandate', mandate.batch_id,
               unit.entity_id, unit.display_name, binding.siren
        FROM read_model.projected_position AS position
        JOIN ingestion.source_scope AS checked ON (checked.source, checked.scope) = ('bodacc', position.external_id)
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (checked.source, checked.revision)
        LEFT JOIN ingestion.bodacc_mandate_check AS mandate ON mandate.batch_id = batch.id AND mandate.outcome = 'confirmed'
        LEFT JOIN LATERAL (
            SELECT organization.legal_unit_id, organization.legal_unit_observation_id, organization.siren
            FROM read_model.corporate_mandate_organization AS organization
            WHERE (organization.position_observation_id, organization.position_key, organization.mandate_batch_id, organization.siren)
                = (position.observation_id, position.external_id, mandate.batch_id, mandate.siren)
            LIMIT 1
        ) AS binding ON true
        LEFT JOIN read_model.projected_identity AS unit ON (unit.entity_id, unit.observation_id)
            = (binding.legal_unit_id, binding.legal_unit_observation_id)
        WHERE position.observation_id = ANY(@ids) AND position.source = 'hatvp';
        """;

    private const string FactKeys = """
        SELECT edge.observation_id AS EvidenceId, min(edge.edge_id) AS FactId
        FROM read_model.graph_edge AS edge
        WHERE edge.observation_id = ANY(@ids) AND edge.fact_kind = 'position'
          AND read_model.ordinary_graph_edge_is_public(edge)
        GROUP BY edge.observation_id;
        """;

    private const string CorporateRegistryEvidence = """
        SELECT binding.position_observation_id AS PositionEvidenceId, 'corporate_registry' AS Kind,
               NULL::text AS EffectiveOn, batch.source, batch.revision, proof.assertion_kind AS AssertionKind,
               proof.external_id AS ObservationKey, proof.locator, document.producer, document.title AS Document,
               document.url AS DocumentUrl, document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.license, proof.document_references AS OtherReferences, NULL::text AS RecordUrl,
               document.published_on::text AS PublishedOn, document.collected_at AS CollectedAt,
               'legal-register' AS Nature, NULL::text AS ObservedOn
        FROM read_model.corporate_mandate_organization AS binding
        JOIN ingestion.observation AS proof ON proof.id = binding.legal_unit_observation_id
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        WHERE binding.position_observation_id = ANY(@ids)
        ORDER BY binding.position_observation_id
        """;

    private const string AppointmentEvidence = """
        SELECT position.id AS PositionEvidenceId, support.kind AS Kind, support.effective_on::text AS EffectiveOn,
               batch.source, batch.revision, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.license, proof.document_references AS OtherReferences,
               NULL::text AS RecordUrl, NULL::text AS PublishedOn, NULL::timestamptz AS CollectedAt, NULL::text AS Nature,
               NULL::text AS ObservedOn
        FROM unnest(@ids::bigint[]) AS position(id)
        CROSS JOIN LATERAL read_model.position_fact_evidence_at(position.id) AS support
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = support.supporting_observation_id LIMIT 1
        ) AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        WHERE CASE WHEN batch.publication_scope = '' THEN EXISTS (
            SELECT FROM knowledge.source_projection AS published
            WHERE published.source = batch.source AND published.revision >= batch.revision
        ) ELSE read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision) END
        ORDER BY position.id, support.effective_on, support.supporting_observation_id;
        """;
}
