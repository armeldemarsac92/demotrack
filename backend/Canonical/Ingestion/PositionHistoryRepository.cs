using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class PositionHistoryRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<Dictionary<long, string?>> ReadAsync(ObservationSnapshot input, HashSet<string> incoming)
    {
        incoming.UnionWith(input.Corrections.Select(c => c.ObsoleteKey));

        var missing = await db.QueryAsync<PositionHistory.Episode>(Command("""
            WITH missing AS MATERIALIZED (
                SELECT coalesce(prior.origin_id, p.observation_id) AS id, p.external_id, p.revision
                FROM knowledge.source_projection current
                JOIN read_model.projected_position p USING (source, revision)
                LEFT JOIN ingestion.position_history prior USING (observation_id)
                WHERE p.source = @Source AND NOT (p.external_id = ANY(@keys))
            )
            SELECT role.observation_id AS "Id", role.temporal_status AS "Status",
                   role.person_key AS "Person", person.given_name AS "Given", person.family_name AS "Family",
                   person.observation_id AS "Holder", role.organization_key AS "Office", org.observation_id AS "Organization",
                   org.organization_kind AS "OrganizationKind", org.registry_identifiers AS "Identifiers"
            FROM missing m
            JOIN ingestion.position_observation role ON role.observation_id = m.id
            JOIN knowledge.snapshot_publication publication ON publication.batch_id = role.batch_id
            JOIN ingestion.batch origin ON origin.id = role.batch_id AND origin.source = @Source
            JOIN ingestion.person_observation person
              ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
            JOIN ingestion.organization_observation org
              ON (org.batch_id, org.source_entity_id) = (role.batch_id, role.organization_key)
            LEFT JOIN ingestion.mandate_period period ON period.observation_id = role.observation_id
            WHERE origin.publication_scope = '' AND origin.publication_mode = 'snapshot'
              AND role.temporal_status <> 'planned' AND NOT role.temporal_conflict AND role.employer_person_key IS NULL
              -- An accepted but undelivered correction can invalidate a fact.
              -- Merely repeating the same fact at a new locator cannot.
              AND NOT EXISTS (
                  SELECT FROM ingestion.batch next
                  LEFT JOIN ingestion.position_snapshot s ON s.batch_id = next.id
                  WHERE next.source = @Source AND next.publication_scope = '' AND next.revision > m.revision
                    AND (s.corrections @> jsonb_build_array(jsonb_build_object('ObsoleteKey', m.external_id)) OR EXISTS (
                        SELECT FROM ingestion.observation o
                        JOIN ingestion.position_observation changed ON changed.observation_id = o.id
                        LEFT JOIN ingestion.mandate_period changed_period ON changed_period.observation_id = o.id
                        JOIN ingestion.person_observation holder
                          ON (holder.batch_id, holder.source_entity_id) = (changed.batch_id, changed.person_key)
                        WHERE (o.batch_id, o.external_id) = (next.id, m.external_id)
                          AND NOT EXISTS (SELECT FROM ingestion.position_history h WHERE h.observation_id = o.id)
                          AND (to_jsonb(changed) - 'batch_id' - 'observation_id', holder.normalized_name,
                               changed_period.starts_on, changed_period.ends_on, changed_period.start_precision, changed_period.end_precision)
                              IS DISTINCT FROM
                              (to_jsonb(role) - 'batch_id' - 'observation_id', person.normalized_name,
                               period.starts_on, period.ends_on, period.start_precision, period.end_precision)))
              )
              AND 3 = (
                  SELECT count(*) FROM unnest(ARRAY[role.observation_id, person.observation_id, org.observation_id]) ref(id)
                  JOIN LATERAL (
                      SELECT FROM ingestion.public_observation o
                      WHERE o.id = ref.id AND o.assertion_kind = 'official_record' AND o.observed_on IS NOT NULL
                        AND NOT EXISTS (SELECT FROM ingestion.observation_document l
                            JOIN ingestion.withdrawn_document w ON w.id = l.document_id WHERE l.observation_id = o.id)
                      LIMIT 1
                  ) visible ON true)
            ORDER BY origin.revision DESC, role.observation_id
            """, new { input.Source, keys = incoming.ToArray() }));
        return PositionHistory.Admit(input, missing);
    }

    // The receipt describes a collection of distinct original documents.
    // Its internal URN cannot be used as evidence. Withdrawal keys follow
    // each document, so withdrawing the new roster does not retire the old one.
    internal Task<long> ManifestAsync(long input, long revision, IEnumerable<long> admitted) =>
        db.QuerySingleAsync<long>(Command("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
            SELECT source, 'position-history', 'collection:' || @revision, producer, title,
                   'urn:demotrack:position-history:' || source || ':' || @revision, license, collected_at,
                   encode(sha256(convert_to(jsonb_build_array(sha256, @origins)::text, 'UTF8')), 'hex')
            FROM ingestion.document WHERE id = @input RETURNING id
            """, new { input, revision, origins = admitted.Order().ToArray() }));

    internal async Task SaveAsync(Guid batchId, long documentId, ObservationSnapshot input,
        Dictionary<long, string?> admitted)
    {
        await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
            VALUES (@batchId, @documentId, @corrections::jsonb)
            """, new { batchId, documentId, corrections = JsonSerializer.Serialize(input.Corrections) }));
        if (admitted.Count == 0)
            return;

        var args = new { batchId, documentId, ids = admitted.Keys.ToArray(), statuses = admitted.Values.ToArray() };
        await db.ExecuteAsync(Command(CopyEvidence, args));
        await db.ExecuteAsync(Command(CopyDetails, args));
    }

    private const string CopyEvidence = """
        INSERT INTO ingestion.observation_document (observation_id, document_id)
        SELECT id, @documentId FROM ingestion.observation WHERE batch_id = @batchId;

        WITH origin AS MATERIALIZED (
            SELECT * FROM ingestion.observation WHERE id = ANY(@ids)
        ), admitted AS (
            INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind,
                locator, assertion_kind, visibility, observed_on, document_references)
            SELECT @batchId, external_id, source_record_id, kind, locator, assertion_kind,
                   visibility, observed_on, document_references
            FROM origin RETURNING id, external_id
        ), history AS (
            INSERT INTO ingestion.position_history(observation_id, batch_id, origin_id, origin_batch)
            SELECT admitted.id, @batchId, origin.id, origin.batch_id
            FROM admitted JOIN origin USING (external_id)
            RETURNING observation_id, origin_id, origin_batch
        ), aliases AS (
            INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
            SELECT h.observation_id, alias.scope, alias.external_id, alias.carry_forward
            FROM history h JOIN ingestion.observation_withdrawal_key alias ON alias.observation_id = h.origin_id
        ), exclusions AS (
            INSERT INTO ingestion.observation_exclusion_group(observation_id, group_key, member_key, member_aliases)
            SELECT h.observation_id, g.group_key, g.member_key, g.member_aliases
            FROM history h JOIN ingestion.observation_exclusion_group g ON g.observation_id = h.origin_id
        )
        INSERT INTO ingestion.observation_document(observation_id, document_id)
        SELECT h.observation_id, coalesce(linked.document_id, origin.document_id)
        FROM history h JOIN ingestion.batch origin ON origin.id = h.origin_batch
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = h.origin_id;

        -- The original source visibility contract also checks linked files
        -- on restored installations whose snapshot checks predate attachments.
        INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
        SELECT proof.id, 'document', key, false
        FROM ingestion.observation proof
        JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
        JOIN ingestion.document doc ON doc.id = linked.document_id
        CROSS JOIN LATERAL unnest(doc.withdrawal_keys) keys(key)
        WHERE proof.batch_id = @batchId AND key IS NOT NULL AND key <> ''
        ON CONFLICT DO NOTHING
        """;

    private const string CopyDetails = """
        INSERT INTO ingestion.person_observation (observation_id, batch_id, source_entity_id,
            given_name, family_name, normalized_name, normalized_name_parts, identifier_authority, profile_url)
        SELECT h.observation_id, @batchId, p.source_entity_id, p.given_name, p.family_name,
               p.normalized_name, p.normalized_name_parts, p.identifier_authority, p.profile_url
        FROM ingestion.position_history h JOIN ingestion.person_observation p ON p.observation_id = h.origin_id
        WHERE h.batch_id = @batchId;

        INSERT INTO ingestion.organization_observation (observation_id, batch_id, source_entity_id, display_name,
            normalized_name, institution_key, organization_kind, sector, original_type, former_names, registry_identifiers,
            registry_authority, siren_evidence, invalid_siret, published_acronym, mission, website, usage_name,
            lobbying_sectors, lobbying_categories, lobbying_locators)
        SELECT h.observation_id, @batchId, o.source_entity_id, o.display_name, o.normalized_name, o.institution_key,
               o.organization_kind, o.sector, o.original_type, o.former_names, o.registry_identifiers, o.registry_authority,
               o.siren_evidence, o.invalid_siret, o.published_acronym, o.mission, o.website, o.usage_name,
               o.lobbying_sectors, o.lobbying_categories, o.lobbying_locators
        FROM ingestion.position_history h JOIN ingestion.organization_observation o ON o.observation_id = h.origin_id
        WHERE h.batch_id = @batchId;

        INSERT INTO ingestion.position_observation (observation_id, batch_id, person_key, organization_key,
            title, normalized_title, position_kind, temporal_status, effective_from, effective_to, effective_from_precision,
            effective_to_precision, source_published_on, effective_from_raw, effective_to_raw, declared_retained,
            municipality_code, municipality_code_locator, temporal_conflict, elected_at, source_status,
            mandate_basis, mandate_role, mandate_authorities)
        SELECT h.observation_id, @batchId, p.person_key, p.organization_key, p.title, p.normalized_title,
               p.position_kind, admitted.status, p.effective_from, p.effective_to, p.effective_from_precision,
               p.effective_to_precision, p.source_published_on, p.effective_from_raw, p.effective_to_raw,
               p.declared_retained, p.municipality_code, p.municipality_code_locator, p.temporal_conflict, p.elected_at,
               p.source_status, p.mandate_basis, p.mandate_role, p.mandate_authorities
        FROM unnest(@ids, @statuses::text[]) admitted(id, status)
        JOIN ingestion.position_history h ON h.origin_id = admitted.id
        JOIN ingestion.position_observation p ON p.observation_id = h.origin_id
        WHERE h.batch_id = @batchId;

        INSERT INTO ingestion.mandate_period (observation_id, starts_on, ends_on, start_raw, end_raw,
            start_precision, end_precision, start_locator, end_locator, function_start_locator, function_end_locator)
        SELECT h.observation_id, p.starts_on, p.ends_on, p.start_raw, p.end_raw, p.start_precision, p.end_precision,
               p.start_locator, p.end_locator, p.function_start_locator, p.function_end_locator
        FROM ingestion.position_history h JOIN ingestion.mandate_period p ON p.observation_id = h.origin_id
        WHERE h.batch_id = @batchId
        """;
}
