CREATE FUNCTION knowledge.capture_regional_mandate_changes()
RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    IF current_setting('demotrack.qualification_regional_index', true) IS DISTINCT FROM 'on'
       OR NOT EXISTS (
           SELECT FROM regional_changes WHERE (visibility_scope, target_kind) = ('public', 'regional-mandate')
       )
    THEN
        RETURN NULL;
    END IF;

    IF to_regclass('pg_temp.regional_mandate_changes') IS NULL THEN
        CREATE TEMP TABLE regional_mandate_changes (
            block_value text NOT NULL,
            competition_scope text,
            has_removal boolean NOT NULL,
            UNIQUE NULLS NOT DISTINCT (block_value, competition_scope)
        ) ON COMMIT DROP;
    END IF;

    INSERT INTO pg_temp.regional_mandate_changes (block_value, competition_scope, has_removal)
    SELECT DISTINCT change.block_value,
           CASE WHEN batch.id IS NOT NULL THEN jsonb_build_array(batch.source, batch.publication_scope)::text END,
           TG_OP = 'DELETE'
    FROM regional_changes AS change
    LEFT JOIN ingestion.position_observation AS position
      ON change.block_kind = 'mention' AND position.observation_id = change.observation_id
    LEFT JOIN ingestion.batch AS batch ON batch.id = position.batch_id
    WHERE (change.visibility_scope, change.target_kind) = ('public', 'regional-mandate')
    ON CONFLICT (block_value, competition_scope) DO UPDATE
    SET has_removal = regional_mandate_changes.has_removal OR excluded.has_removal;
    RETURN NULL;
END;
$$;

CREATE TRIGGER reconciliation_regional_mandates_added
AFTER INSERT ON knowledge.reconciliation_candidate_evidence
REFERENCING NEW TABLE AS regional_changes
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.capture_regional_mandate_changes();

CREATE TRIGGER reconciliation_regional_mandates_removed
AFTER DELETE ON knowledge.reconciliation_candidate_evidence
REFERENCING OLD TABLE AS regional_changes
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.capture_regional_mandate_changes();

CREATE FUNCTION knowledge.refresh_changed_regional_mandate_deferrals()
RETURNS SETOF uuid LANGUAGE plpgsql VOLATILE SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    added_blocks text[];
    removed_blocks text[];
    scoped_changes jsonb;
BEGIN
    IF current_setting('demotrack.qualification_regional_index', true) IS DISTINCT FROM 'on'
       OR to_regclass('pg_temp.regional_mandate_changes') IS NULL
    THEN
        RETURN;
    END IF;

    WITH changes AS (
        DELETE FROM pg_temp.regional_mandate_changes RETURNING block_value, competition_scope, has_removal
    )
    SELECT array_agg(block_value) FILTER (WHERE competition_scope IS NULL AND NOT has_removal),
           array_agg(block_value) FILTER (WHERE competition_scope IS NULL AND has_removal),
           jsonb_agg(to_jsonb(changes)) FILTER (WHERE competition_scope IS NOT NULL)
    INTO added_blocks, removed_blocks, scoped_changes FROM changes;

    IF added_blocks IS NOT NULL OR removed_blocks IS NOT NULL OR scoped_changes IS NOT NULL THEN
        RETURN QUERY SELECT * FROM knowledge.refresh_regional_mandate_deferrals(added_blocks, removed_blocks, scoped_changes);
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.official_position_affiliation_candidates(
    scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH mode AS MATERIALIZED (
        SELECT current_setting('demotrack.qualification_regional_index', true) IS NOT DISTINCT FROM 'on' AS indexed
    ), mentions AS MATERIALIZED (
        SELECT input.* FROM knowledge.official_affiliation_matching_input AS input, mode
        WHERE affiliation_identity_role = 'mention'
          AND (NOT mode.indexed OR NOT elected_mandate)
          AND (scope_key IS NULL OR publication_scope = scope_key)
          AND (aliases IS NULL OR person_id = ANY(aliases))
    ), reference_positions AS MATERIALIZED (
        SELECT input.* FROM knowledge.official_affiliation_matching_input AS input, mode
        WHERE affiliation_identity_role = 'reference'
          AND (NOT mode.indexed OR NOT elected_mandate)
          AND (claimants IS NULL OR person_id = ANY(claimants))
    ), matching AS MATERIALIZED (
        SELECT reference.person_id AS claimant_id, mention.person_id AS subject_id,
               reference.observation_id AS claim_observation_id, mention.observation_id AS decision_observation_id,
               mention.competition_scope
        FROM mentions AS mention
        JOIN reference_positions AS reference
          ON (reference.name_key, reference.institution_key, reference.normalized_title, reference.elected_mandate) =
             (mention.name_key, mention.institution_key, mention.normalized_title, mention.elected_mandate)
        WHERE reference.source <> mention.source AND reference.person_id <> mention.person_id
          AND reference.document_sha256 <> mention.document_sha256
          AND knowledge.official_affiliation_periods_agree(reference.elected_mandate, reference.mandate_start, mention.mandate_start,
              reference.observed_on, mention.observed_on, mention.affiliation_hearing_on)
    )
    SELECT matching.* FROM matching
    CROSS JOIN LATERAL (
        SELECT FROM knowledge.official_public_position_proof AS proof
        WHERE proof.observation_id = matching.claim_observation_id LIMIT 1
    ) AS reference_proof
    CROSS JOIN LATERAL (
        SELECT FROM knowledge.official_public_position_proof AS proof
        WHERE proof.observation_id = matching.decision_observation_id LIMIT 1
    ) AS mention_proof
    UNION ALL
    SELECT * FROM knowledge.regional_mandate_candidate_pairs(scope_key, claimants, aliases)
    WHERE current_setting('demotrack.qualification_regional_index', true) = 'on';
$$;
