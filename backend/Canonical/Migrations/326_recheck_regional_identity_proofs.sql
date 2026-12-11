ALTER TABLE knowledge.official_affiliation_link_recheck
    ADD COLUMN recheck_regional boolean NOT NULL DEFAULT false;

CREATE FUNCTION knowledge.queue_dated_positions_for_people(people uuid[], include_regional boolean)
RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH RECURSIVE affected(id) AS (
        SELECT unnest(people)
        UNION
        SELECT adjacent.id FROM affected
        CROSS JOIN LATERAL (
            SELECT alias_id AS id FROM knowledge.identity_publication_link WHERE canonical_id = affected.id
            UNION
            SELECT canonical_id FROM knowledge.identity_publication_link WHERE alias_id = affected.id
        ) AS adjacent
    ), regional AS (
        INSERT INTO knowledge.official_affiliation_link_recheck (alias_id, recheck_regional)
        SELECT id, true FROM affected
        WHERE include_regional
          AND current_setting('demotrack.qualification_regional_index', true) = 'on'
          AND EXISTS (
              SELECT FROM (VALUES ('reference'), ('mention')) AS role(value)
              JOIN knowledge.reconciliation_candidate_evidence AS entry
                ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.representative) =
                   ('public', 'regional-mandate', role.value, affected.id::text)
          )
        ORDER BY id
        ON CONFLICT (alias_id) DO UPDATE SET recheck_regional = true
        WHERE NOT official_affiliation_link_recheck.recheck_regional
    ), pairs AS (
        SELECT LEAST(link.canonical_id, link.alias_id) AS first_person, GREATEST(link.canonical_id, link.alias_id) AS second_person
        FROM affected JOIN knowledge.identity_publication_link AS link ON link.alias_id = affected.id
        WHERE NOT EXISTS (
            SELECT FROM (VALUES (link.canonical_id), (link.alias_id)) AS endpoint(id)
            WHERE NOT EXISTS (
                SELECT FROM read_model.projected_position AS projected
                JOIN ingestion.position_observation AS position ON position.observation_id = projected.observation_id
                WHERE projected.person_id = endpoint.id AND position.position_kind = 'elected_mandate'
                  AND position.affiliation_identity_role IS NOT NULL
            )
        )
        UNION
        SELECT LEAST(saved.canonical_id, saved.alias_id), GREATEST(saved.canonical_id, saved.alias_id)
        FROM affected JOIN knowledge.dated_official_position_fact AS saved ON saved.canonical_id = affected.id
        UNION
        SELECT LEAST(saved.canonical_id, saved.alias_id), GREATEST(saved.canonical_id, saved.alias_id)
        FROM affected JOIN knowledge.dated_official_position_fact AS saved ON saved.alias_id = affected.id
    )
    INSERT INTO knowledge.dated_position_recheck (first_person, second_person)
    SELECT first_person, second_person FROM pairs WHERE first_person <> second_person
    ORDER BY first_person, second_person ON CONFLICT DO NOTHING;
$$;

CREATE OR REPLACE FUNCTION knowledge.queue_dated_positions_for_people(people uuid[])
RETURNS void LANGUAGE sql SET jit = off AS $$
    SELECT knowledge.queue_dated_positions_for_people(people, false);
$$;

CREATE OR REPLACE FUNCTION knowledge.queue_dated_positions_after_links() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT canonical_id FROM changed_identity_links UNION SELECT alias_id FROM changed_identity_links
    ), EXISTS (SELECT FROM changed_identity_links WHERE method <> 'official_position_affiliation'));
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.queue_dated_positions_after_identity_decisions() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT DISTINCT member.id FROM written_identity_decisions AS transition
        JOIN knowledge.identity_candidate AS candidate
            USING (method, rule_version, claim_observation_id, decision_observation_id)
        CROSS JOIN LATERAL (VALUES (candidate.claimant_id), (candidate.subject_id)) AS member(id)
    ), EXISTS (SELECT FROM written_identity_decisions WHERE method <> 'official_position_affiliation'));
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.recheck_dated_official_position_exclusion() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(501794120947239668);
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT person.id FROM knowledge.identity AS person
        WHERE person.kind = 'person' AND (person.source, person.source_entity_id) IN (
            (NEW.left_source, NEW.left_id), (NEW.right_source, NEW.right_id)
        )
    ), true);
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_changed_regional_mandate_deferrals()
RETURNS SETOF uuid LANGUAGE plpgsql VOLATILE SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    added_blocks text[];
    removed_blocks text[];
    scoped_changes jsonb;
    identity_blocks text[];
    identity_scopes jsonb;
BEGIN
    IF current_setting('demotrack.qualification_regional_index', true) IS DISTINCT FROM 'on' THEN
        RETURN;
    END IF;

    IF to_regclass('pg_temp.regional_mandate_changes') IS NOT NULL THEN
        WITH changes AS (
            DELETE FROM pg_temp.regional_mandate_changes RETURNING block_value, competition_scope, has_removal
        )
        SELECT array_agg(block_value) FILTER (WHERE competition_scope IS NULL AND NOT has_removal),
               array_agg(block_value) FILTER (WHERE competition_scope IS NULL AND has_removal),
               jsonb_agg(to_jsonb(changes)) FILTER (WHERE competition_scope IS NOT NULL)
        INTO added_blocks, removed_blocks, scoped_changes FROM changes;
    END IF;

    WITH people AS (
        UPDATE knowledge.official_affiliation_link_recheck SET recheck_regional = false
        WHERE recheck_regional RETURNING alias_id
    ), affected AS (
        SELECT DISTINCT entry.block_value,
               CASE WHEN batch.id IS NOT NULL THEN jsonb_build_array(batch.source, batch.publication_scope)::text END
                   AS competition_scope, true AS has_removal
        FROM people
        CROSS JOIN (VALUES ('reference'), ('mention')) AS role(value)
        JOIN knowledge.reconciliation_candidate_evidence AS entry
          ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.representative) =
             ('public', 'regional-mandate', role.value, people.alias_id::text)
        LEFT JOIN ingestion.position_observation AS position
          ON entry.block_kind = 'mention' AND position.observation_id = entry.observation_id
        LEFT JOIN ingestion.batch AS batch ON batch.id = position.batch_id
    )
    SELECT array_agg(block_value) FILTER (WHERE competition_scope IS NULL),
           jsonb_agg(to_jsonb(affected)) FILTER (WHERE competition_scope IS NOT NULL)
    INTO identity_blocks, identity_scopes FROM affected;

    -- Identity regrouping can increase or decrease the number of viable representatives.
    IF added_blocks IS NOT NULL OR removed_blocks IS NOT NULL OR scoped_changes IS NOT NULL
       OR identity_blocks IS NOT NULL OR identity_scopes IS NOT NULL
    THEN
        RETURN QUERY SELECT * FROM knowledge.refresh_regional_mandate_deferrals(
            added_blocks, removed_blocks || identity_blocks, coalesce(scoped_changes, '[]'::jsonb) || coalesce(identity_scopes, '[]'::jsonb));
    END IF;
END;
$$;
