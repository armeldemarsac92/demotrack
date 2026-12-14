-- Search can match a public alias. These pairs only suggest result IDs.
-- The reader checks the actual resolution before returning a hit.
CREATE VIEW read_model.search_alias AS
SELECT claimant_id AS alias_id, subject_id AS canonical_id
FROM knowledge.identity_candidate
WHERE method = 'exact_legal_unit_siren' AND rule_version = 1 AND state = 'confirmed';

DO $migration$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.search_alias AS
        SELECT claimant_id AS alias_id, subject_id AS canonical_id
        FROM knowledge.identity_candidate
        WHERE method = 'exact_legal_unit_siren' AND rule_version = 1 AND state = 'confirmed'
        UNION SELECT alias_id, canonical_id FROM knowledge.identity_publication_link
        UNION SELECT organization_alias_id, organization_anchor_id
            FROM knowledge.graph_documentary_position_pair;
    END IF;
END
$migration$;

-- A register entry can be published by SIREN, outside the directory snapshot.
-- Test just this observation. A checked batch cannot publish another row.
CREATE FUNCTION read_model.search_registration(proof_id bigint, source_id text)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $unit$
BEGIN
    RETURN EXISTS (
        SELECT FROM (
            SELECT observation_id FROM knowledge.verified_unit
            WHERE siren = substring(source_id FROM '^entreprises:siren:([0-9]{9})$') LIMIT 1
        ) AS unit WHERE unit.observation_id = proof_id
    );
END
$unit$;

-- Same separators, combining marks and ligatures as ObservationNames.Normalize.
CREATE FUNCTION read_model.search_label(label text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $label$
    SELECT trim(regexp_replace(replace(replace(
        regexp_replace(lower(normalize(label, NFD)), U&'[\0300-\036f]', '', 'g'),
        'œ', 'oe'), 'æ', 'ae'), '[^[:alnum:]]+', ' ', 'g'));
$label$;

CREATE INDEX organization_other_names_idx ON ingestion.organization_observation (observation_id)
    WHERE published_acronym IS NOT NULL OR acronym IS NOT NULL OR usage_name IS NOT NULL OR cardinality(former_names) > 0;
