CREATE INDEX official_affiliation_position_batch_person_idx
    ON ingestion.position_observation (batch_id, person_key, observation_id)
    WHERE affiliation_identity_role IS NOT NULL;

CREATE INDEX observation_document_by_document_idx
    ON ingestion.observation_document (document_id, observation_id);

CREATE FUNCTION knowledge.regional_mandate_block(name_parts text[], region text, title text, starts_on date)
RETURNS text LANGUAGE sql STABLE STRICT AS $$
    SELECT CASE WHEN cardinality(name_parts) = 2 AND name_parts[1] <> '' AND name_parts[2] <> ''
                     AND region ~ '^insee:region:[0-9]{2}$' AND title <> '' AND isfinite(starts_on)
                THEN jsonb_build_array(name_parts, region, title, starts_on)::text END;
$$;

CREATE VIEW knowledge.regional_mandate_index_input AS
SELECT role.batch_id, role.observation_id, input.affiliation_identity_role AS block_kind,
       block.value AS block_value, input.person_id::text AS representative
FROM ingestion.position_observation AS role
CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(role.observation_id) AS input
CROSS JOIN LATERAL (VALUES (knowledge.regional_mandate_block(
    input.name_key, input.institution_key, input.normalized_title, input.mandate_start))) AS block(value)
WHERE role.position_kind = 'elected_mandate' AND role.affiliation_identity_role IS NOT NULL
  AND block.value IS NOT NULL;

-- Run after projection so both the replaced supports and the new edition's proofs are available.
CREATE FUNCTION knowledge.refresh_reconciliation_regional_scope(source_key text, projection_scope text)
RETURNS SETOF text LANGUAGE sql VOLATILE STRICT SET jit = off AS $$
    WITH projected_revision AS (
        SELECT revision FROM knowledge.source_projection WHERE source = source_key AND projection_scope = ''
        UNION ALL
        SELECT revision FROM knowledge.scope_projection WHERE (source, scope) = (source_key, projection_scope)
    ), current_entries AS MATERIALIZED (
        SELECT entry.* FROM projected_revision AS projected
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
            (source_key, projection_scope, projected.revision)
        JOIN knowledge.regional_mandate_index_input AS entry ON entry.batch_id = batch.id
    ), retired AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence AS entry
        USING ingestion.batch AS batch, ingestion.position_observation AS role
        WHERE (batch.source, batch.publication_scope) = (source_key, projection_scope)
          AND role.batch_id = batch.id AND role.position_kind = 'elected_mandate' AND role.affiliation_identity_role IS NOT NULL
          AND entry.observation_id = role.observation_id
          AND (entry.visibility_scope, entry.target_kind) = ('public', 'regional-mandate')
          AND NOT EXISTS (
              SELECT FROM current_entries AS current
              WHERE (current.observation_id, current.block_kind, current.block_value, current.representative) =
                    (entry.observation_id, entry.block_kind, entry.block_value, entry.representative)
          )
        RETURNING entry.block_value
    ), added AS (
        INSERT INTO knowledge.reconciliation_candidate_evidence
            (visibility_scope, target_kind, block_kind, block_value, representative, observation_id)
        SELECT 'public', 'regional-mandate', block_kind, block_value, representative, observation_id
        FROM current_entries
        ON CONFLICT DO NOTHING
        RETURNING block_value
    )
    SELECT block_value FROM retired
    UNION
    SELECT block_value FROM added;
$$;

-- Share the withdrawal dependencies with the existing affiliation recheck.
CREATE OR REPLACE FUNCTION knowledge.official_affiliation_withdrawal_claimants(
    method_key text, version integer, withdrawal_source text, withdrawal_scope text, withdrawal_key text)
RETURNS SETOF uuid LANGUAGE sql VOLATILE SET jit = off AS $$
    WITH requested_document_keys AS MATERIALIZED (
        SELECT key.external_id FROM ingestion.withdrawal_lookup_keys(withdrawal_source, withdrawal_scope, withdrawal_key) AS key
        WHERE key.scope = 'document'
    ), affected_evidence AS MATERIALIZED (
        SELECT matched.id
        FROM ingestion.observations_affected_by_withdrawal(withdrawal_source, withdrawal_scope, withdrawal_key) AS matched(id)
        WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(matched.id))
        UNION
        SELECT linked.observation_id
        FROM requested_document_keys AS requested
        JOIN ingestion.withdrawn_document AS document ON (document.source, document.withdrawal_key) = (withdrawal_source, requested.external_id)
        JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
        UNION
        SELECT observation.id
        FROM requested_document_keys AS requested
        JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
            (withdrawal_source, 'document', requested.external_id) AND withdrawn.source = 'jorf'
        JOIN ingestion.document AS document ON document.source = withdrawn.source
          AND starts_with(withdrawn.external_id, 'jorf:' || document.sha256 || ':year:')
        JOIN ingestion.batch AS batch ON batch.document_id = document.id AND batch.source = document.source
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        WHERE ingestion.jorf_stock_withdrawal_applies(requested.external_id, document.version, document.sha256, observation.observed_on)
    ), affected_positions AS MATERIALIZED (
        SELECT role.observation_id, role.affiliation_identity_role, role.position_kind
        FROM affected_evidence AS affected
        JOIN ingestion.position_observation AS role ON role.observation_id = affected.id
        WHERE role.affiliation_identity_role IS NOT NULL
        UNION
        SELECT role.observation_id, role.affiliation_identity_role, role.position_kind
        FROM affected_evidence AS affected
        JOIN ingestion.person_observation AS person ON person.observation_id = affected.id
        JOIN ingestion.position_observation AS role ON (role.batch_id, role.person_key) = (person.batch_id, person.source_entity_id)
        WHERE role.affiliation_identity_role IS NOT NULL
        UNION
        SELECT role.observation_id, role.affiliation_identity_role, role.position_kind
        FROM affected_evidence AS affected
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = affected.id
        JOIN ingestion.position_observation AS role ON (role.batch_id, role.organization_key) =
            (organization.batch_id, organization.source_entity_id)
        WHERE role.affiliation_identity_role IS NOT NULL
    ), retired AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence AS entry
        USING affected_positions AS role
        WHERE role.position_kind = 'elected_mandate' AND entry.observation_id = role.observation_id
          AND (entry.visibility_scope, entry.target_kind) = ('public', 'regional-mandate')
          AND NOT EXISTS (SELECT FROM knowledge.official_public_affiliation_by_id(entry.observation_id))
    )
    SELECT DISTINCT candidate.claimant_id
    FROM affected_positions AS role
    JOIN knowledge.identity_candidate AS candidate ON
        (role.affiliation_identity_role = 'reference' AND role.observation_id = candidate.claim_observation_id
         OR role.affiliation_identity_role = 'mention' AND role.observation_id = candidate.decision_observation_id)
    CROSS JOIN LATERAL (
        SELECT input.observation_id, input.person_id, input.affiliation_identity_role
        FROM knowledge.official_public_position_input AS input
        WHERE (input.observation_id, input.affiliation_identity_role) = (role.observation_id, role.affiliation_identity_role)
          AND input.person_id = CASE WHEN role.affiliation_identity_role = 'reference' THEN candidate.claimant_id ELSE candidate.subject_id END
        LIMIT 1
    ) AS endpoint
    WHERE (candidate.method, candidate.rule_version) = (method_key, version) AND candidate.state <> 'superseded'
      AND NOT EXISTS (
          SELECT FROM knowledge.official_public_position_proof AS proof
          WHERE (proof.observation_id, proof.person_id, proof.affiliation_identity_role) =
                (endpoint.observation_id, endpoint.person_id, endpoint.affiliation_identity_role)
      );
$$;

INSERT INTO knowledge.reconciliation_candidate_evidence
    (visibility_scope, target_kind, block_kind, block_value, representative, observation_id)
SELECT 'public', 'regional-mandate', block_kind, block_value, representative, observation_id
FROM knowledge.regional_mandate_index_input
ON CONFLICT DO NOTHING;
