-- Existing manifests and historical group reviews covered people. Keep
-- their scope if two registries happen to reuse a local key across types.
ALTER TABLE knowledge.identity_exclusion ADD COLUMN entity_kind text NOT NULL DEFAULT 'person'
    CHECK (entity_kind IN ('person', 'organization'));
DROP INDEX knowledge.identity_exclusion_active_pair_idx;
CREATE UNIQUE INDEX identity_exclusion_active_pair_idx ON knowledge.identity_exclusion
    (entity_kind, left_source, left_id, right_source, right_id) WHERE restored_at IS NULL;

-- Resolve the legacy exclusion keys once against both members' canonical
-- type. Before this migration the lookup silently ignored organizations.
CREATE OR REPLACE FUNCTION knowledge.identity_exclusion_partners(entity_id uuid)
RETURNS SETOF uuid LANGUAGE sql STABLE STRICT AS $$
    SELECT other.id
    FROM knowledge.identity member
    JOIN knowledge.identity_exclusion exclusion
      ON (exclusion.left_source, exclusion.left_id) = (member.source, member.source_entity_id)
    JOIN knowledge.identity other
      ON (other.source, other.source_entity_id, other.kind) = (exclusion.right_source, exclusion.right_id, member.kind)
    WHERE member.id = entity_id AND member.kind = exclusion.entity_kind AND exclusion.restored_at IS NULL
    UNION ALL
    SELECT other.id
    FROM knowledge.identity member
    JOIN knowledge.identity_exclusion exclusion
      ON (exclusion.right_source, exclusion.right_id) = (member.source, member.source_entity_id)
    JOIN knowledge.identity other
      ON (other.source, other.source_entity_id, other.kind) = (exclusion.left_source, exclusion.left_id, member.kind)
    WHERE member.id = entity_id AND member.kind = exclusion.entity_kind AND exclusion.restored_at IS NULL
$$;

-- The extended schema already resolves every registered equivalence through
-- these hooks. Its exclusion walk needs evidence before exclusions are applied.
DO $publication$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        INSERT INTO knowledge.identity_resolution_rule
            (method, rule_version, claimant_competition, require_distinct_documents)
        VALUES ('official_organization_registration', 1, 'matching_scope', true);
        INSERT INTO knowledge.identity_publication_proof_adapter
            (method, proof_view, neighbor_view, direct_rule_version, equivalent_organization)
        VALUES ('official_organization_registration', 'read_model.organization_registration_evidence',
                'read_model.organization_registration_evidence', 1, true);
    ELSE
        EXECUTE 'CREATE OR REPLACE VIEW read_model.identity_exclusion_evidence AS ' ||
            trim(trailing ';' FROM pg_get_viewdef('read_model.identity_exclusion_evidence'::regclass)) ||
            ' UNION ALL SELECT canonical_id, alias_id, method FROM read_model.organization_registration_evidence' ||
            ' UNION ALL SELECT canonical_id, alias_id, method FROM read_model.regional_council_identity_link_evidence';

        CREATE VIEW read_model.equivalent_organization_evidence AS
        SELECT canonical_id, alias_id FROM read_model.regional_council_identity_link_evidence
        UNION ALL
        SELECT canonical_id, alias_id FROM read_model.organization_registration_evidence;

        CREATE OR REPLACE FUNCTION read_model.equivalent_organization_anchor(requested_id uuid)
        RETURNS uuid LANGUAGE sql STABLE STRICT SET jit = off AS $$
            SELECT (array_agg(canonical_id))[1]
            FROM read_model.equivalent_organization_evidence
            WHERE alias_id = requested_id AND NOT read_model.identity_link_excluded(canonical_id, alias_id)
            HAVING count(DISTINCT canonical_id) = 1
        $$;

        CREATE OR REPLACE FUNCTION read_model.equivalent_organization_members(anchor_id uuid)
        RETURNS SETOF uuid LANGUAGE sql STABLE STRICT ROWS 2 SET jit = off AS $$
            SELECT DISTINCT alias_id FROM read_model.equivalent_organization_evidence
            WHERE canonical_id = anchor_id AND read_model.equivalent_organization_anchor(alias_id) = anchor_id
        $$;
    END IF;
END;
$publication$;

CREATE VIEW read_model.organization_registration_links AS
SELECT proof.canonical_id, proof.alias_id, proof.method, proof.rule_version, proof.reference_id,
       proof.canonical_observation_id, proof.alias_observation_id, registration.authority, registration.identifier
FROM read_model.organization_registration_evidence proof
JOIN ingestion.organization_registration registration ON registration.observation_id = proof.canonical_observation_id
WHERE read_model.equivalent_organization_anchor(proof.alias_id) = proof.canonical_id
UNION ALL
-- Territorial registrations have an existing typed proof and decision.
-- Expose their records through the same public links without reclassifying them.
SELECT proof.canonical_id, proof.alias_id, proof.method, proof.rule_version, proof.reference_id,
       proof.canonical_observation_id, proof.alias_observation_id, 'insee:region', right(proof.reference_id, 2)
FROM read_model.regional_council_identity_link_evidence proof
WHERE read_model.equivalent_organization_anchor(proof.alias_id) = proof.canonical_id;

-- Search for an alias may find the canonical label only if the graph can
-- resolve it now. Keep the existing selector for all other identity methods.
CREATE OR REPLACE VIEW read_model.search_alias AS
SELECT alias_id, canonical_id FROM read_model.unfiltered_search_alias
WHERE NOT read_model.identity_link_excluded(canonical_id, alias_id)
UNION ALL
SELECT alias_id, canonical_id FROM read_model.organization_registration_links
WHERE method = 'official_organization_registration';

-- Do not strand existing registrations before a cursor already in progress.
UPDATE knowledge.identity_reconciliation_progress
SET inputs = NULL, started_at = NULL, phase = 'Identifiers', last_key = NULL, changed = false,
    pending = NULL, expires_at = NULL, provider_sources = 0, offices = 0, holder_names = 0
WHERE family = 'identity' AND scope = '';
