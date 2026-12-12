SELECT pg_advisory_xact_lock(501794120947239668);

CREATE OR REPLACE FUNCTION knowledge.official_position_affiliation_candidates(
    scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH mentions AS MATERIALIZED (
        SELECT * FROM knowledge.official_affiliation_matching_input
        WHERE affiliation_identity_role = 'mention'
          AND NOT elected_mandate
          AND (scope_key IS NULL OR publication_scope = scope_key)
          AND (aliases IS NULL OR person_id = ANY(aliases))
    ), reference_positions AS MATERIALIZED (
        SELECT * FROM knowledge.official_affiliation_matching_input
        WHERE affiliation_identity_role = 'reference'
          AND NOT elected_mandate
          AND (claimants IS NULL OR person_id = ANY(claimants))
    ), matching AS MATERIALIZED (
        SELECT reference.person_id AS claimant_id, mention.person_id AS subject_id,
               reference.observation_id AS claim_observation_id, mention.observation_id AS decision_observation_id,
               mention.competition_scope
        FROM mentions AS mention
        JOIN reference_positions AS reference
          ON (reference.name_key, reference.institution_key, reference.normalized_title) =
             (mention.name_key, mention.institution_key, mention.normalized_title)
        WHERE reference.source <> mention.source AND reference.person_id <> mention.person_id
          AND reference.document_sha256 <> mention.document_sha256
          AND knowledge.official_affiliation_dates_concordant(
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
    SELECT * FROM knowledge.regional_mandate_candidate_pairs(scope_key, claimants, aliases);
$$;

CREATE OR REPLACE FUNCTION knowledge.capture_regional_mandate_changes()
RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM regional_changes WHERE (visibility_scope, target_kind) = ('public', 'regional-mandate')
    ) THEN
        RETURN NULL;
    END IF;

    IF to_regclass('pg_temp.regional_mandate_changes') IS NULL THEN
        CREATE TEMP TABLE regional_mandate_changes (
            block_value text NOT NULL,
            competition_scope text,
            removed_people uuid[] NOT NULL,
            UNIQUE NULLS NOT DISTINCT (block_value, competition_scope)
        ) ON COMMIT DROP;
    END IF;

    INSERT INTO pg_temp.regional_mandate_changes (block_value, competition_scope, removed_people)
    SELECT change.block_value,
           CASE WHEN batch.id IS NOT NULL THEN jsonb_build_array(batch.source, batch.publication_scope)::text END,
           CASE WHEN TG_OP = 'DELETE' THEN array_agg(DISTINCT change.representative::uuid) ELSE ARRAY[]::uuid[] END
    FROM regional_changes AS change
    LEFT JOIN ingestion.position_observation AS position
      ON change.block_kind = 'mention' AND position.observation_id = change.observation_id
    LEFT JOIN ingestion.batch AS batch ON batch.id = position.batch_id
    WHERE (change.visibility_scope, change.target_kind) = ('public', 'regional-mandate')
    GROUP BY 1, 2
    ON CONFLICT (block_value, competition_scope) DO UPDATE
    SET removed_people = regional_mandate_changes.removed_people || excluded.removed_people;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.queue_dated_positions_for_people(people uuid[], include_regional boolean)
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

CREATE OR REPLACE FUNCTION knowledge.refresh_changed_regional_mandate_deferrals()
RETURNS SETOF uuid LANGUAGE plpgsql VOLATILE SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    added_blocks text[];
    removed_blocks text[];
    scoped_changes jsonb;
    identity_blocks text[];
    identity_scopes jsonb;
BEGIN
    IF to_regclass('pg_temp.regional_mandate_changes') IS NOT NULL THEN
        -- Removing the last viable pair can eliminate every shortlist hit used to find former competitors.
        RETURN QUERY
        WITH affected_reports AS MATERIALIZED (
            SELECT change.block_value, report.regional_competition_scope AS competition_scope, change.removed_people
            FROM pg_temp.regional_mandate_changes AS change
            JOIN knowledge.identity_resolution_deferral AS report ON report.regional_block_value = change.block_value
            WHERE report.closed_at IS NULL AND cardinality(change.removed_people) > 0
              AND (change.competition_scope IS NULL OR report.regional_competition_scope = change.competition_scope)
        ), endpoints AS (
            SELECT unnest(removed_people) AS person_id FROM affected_reports
            UNION
            SELECT entry.representative::uuid
            FROM affected_reports AS report
            CROSS JOIN (VALUES ('reference'), ('mention')) AS role(value)
            JOIN knowledge.reconciliation_candidate_evidence AS entry
              ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
               = ('public', 'regional-mandate', role.value, report.block_value)
            LEFT JOIN ingestion.position_observation AS position
              ON role.value = 'mention' AND position.observation_id = entry.observation_id
            LEFT JOIN ingestion.batch AS batch ON batch.id = position.batch_id
            WHERE role.value = 'reference'
               OR jsonb_build_array(batch.source, batch.publication_scope)::text = report.competition_scope
        )
        SELECT DISTINCT candidate.claimant_id
        FROM endpoints
        JOIN knowledge.identity_candidate AS candidate ON endpoints.person_id IN (candidate.claimant_id, candidate.subject_id)
        WHERE (candidate.method, candidate.rule_version) = ('official_position_affiliation', 1)
          AND candidate.state IN ('eligible', 'confirmed', 'ambiguous');

        WITH changes AS (
            DELETE FROM pg_temp.regional_mandate_changes
            RETURNING block_value, competition_scope, cardinality(removed_people) > 0 AS has_removal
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

CREATE FUNCTION knowledge.regional_mandate_has_reported_competitor(
    selected_claimant uuid, selected_subject uuid, selected_scope text, checked_at timestamptz)
RETURNS boolean LANGUAGE plpgsql STABLE SET jit = off AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.identity_resolution_deferral AS report
        WHERE report.regional_block_value IS NOT NULL
          AND (report.closed_at IS NULL OR report.closed_at > checked_at)
    ) THEN
        RETURN false;
    END IF;

    -- Check documentary rivalry without resolving identity anchors, including a report
    -- closed since the stored decision was last evaluated when checking publication.
    RETURN EXISTS (
        SELECT FROM (VALUES
            ('reference', selected_claimant), ('reference', selected_subject),
            ('mention', selected_claimant), ('mention', selected_subject)
        ) AS endpoint(role, person)
        JOIN knowledge.reconciliation_candidate_evidence AS entry
          ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.representative) =
             ('public', 'regional-mandate', endpoint.role, endpoint.person::text)
        JOIN knowledge.identity_resolution_deferral AS report ON report.regional_block_value = entry.block_value
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        JOIN knowledge.reconciliation_candidate_evidence AS opposite
          ON (opposite.visibility_scope, opposite.target_kind, opposite.block_kind, opposite.block_value) =
             ('public', 'regional-mandate',
              CASE WHEN endpoint.role = 'reference' THEN 'mention' ELSE 'reference' END, entry.block_value)
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(opposite.observation_id) AS peer
        CROSS JOIN LATERAL (VALUES (
            CASE WHEN endpoint.role = 'reference' THEN endpoint.person ELSE peer.person_id END,
            CASE WHEN endpoint.role = 'mention' THEN endpoint.person ELSE peer.person_id END
        )) AS rival(claimant_id, subject_id)
        WHERE (report.closed_at IS NULL OR report.closed_at > checked_at)
          AND (proof.affiliation_identity_role, proof.person_id) = (endpoint.role, endpoint.person)
          AND (peer.affiliation_identity_role, peer.person_id::text) = (opposite.block_kind, opposite.representative)
          AND proof.elected_mandate AND peer.elected_mandate
          AND knowledge.regional_mandate_block(proof.name_key, proof.institution_key,
              proof.normalized_title, proof.mandate_start) = entry.block_value
          AND (peer.name_key, peer.institution_key, peer.normalized_title, peer.mandate_start) =
              (proof.name_key, proof.institution_key, proof.normalized_title, proof.mandate_start)
          AND peer.source <> proof.source AND peer.person_id <> proof.person_id
          AND peer.document_sha256 <> proof.document_sha256
          AND (endpoint.role = 'mention' OR endpoint.person = selected_subject
               OR report.regional_competition_scope = selected_scope)
          AND (CASE WHEN endpoint.role = 'reference' THEN peer.competition_scope ELSE proof.competition_scope END)
              = report.regional_competition_scope
          AND (
              (rival.claimant_id = selected_claimant AND rival.subject_id <> selected_subject
                  AND report.regional_competition_scope = selected_scope)
              OR (rival.subject_id = selected_subject AND rival.claimant_id <> selected_claimant)
              OR rival.claimant_id = selected_subject OR rival.subject_id = selected_claimant
          )
    );
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.identity_resolution_has_unenumerated_competitor(
    method_key text, version integer, selected_claimant uuid, selected_subject uuid, selected_scope text)
RETURNS boolean LANGUAGE plpgsql STABLE SET jit = off AS $$
BEGIN
    IF (method_key, version) IS DISTINCT FROM ('official_position_affiliation', 1) THEN
        RETURN false;
    END IF;
    RETURN knowledge.regional_mandate_has_reported_competitor(
        selected_claimant, selected_subject, selected_scope, NULL);
END;
$$;

CREATE OR REPLACE VIEW read_model.official_position_affiliation_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id, NULL::text AS reference_id,
       candidate.rule_version, candidate.method, candidate.claim_observation_id AS canonical_observation_id,
       candidate.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS candidate
WHERE candidate.method = 'official_position_affiliation' AND candidate.rule_version = 1 AND candidate.state = 'confirmed'
  AND EXISTS (
      SELECT FROM knowledge.official_public_affiliation_by_id(candidate.claim_observation_id) AS reference
      CROSS JOIN knowledge.official_public_affiliation_by_id(candidate.decision_observation_id) AS mention
      WHERE (reference.person_id, reference.affiliation_identity_role) = (candidate.claimant_id, 'reference')
        AND (mention.person_id, mention.affiliation_identity_role, mention.competition_scope) =
            (candidate.subject_id, 'mention', candidate.competition_scope)
        AND (reference.name_key, reference.institution_key, reference.normalized_title, reference.elected_mandate) =
            (mention.name_key, mention.institution_key, mention.normalized_title, mention.elected_mandate)
        AND reference.source <> mention.source AND reference.document_sha256 <> mention.document_sha256
        AND knowledge.official_affiliation_periods_agree(reference.elected_mandate, reference.mandate_start, mention.mandate_start,
            reference.observed_on, mention.observed_on, mention.affiliation_hearing_on)
        -- A confirmed candidate can still await reevaluation when a report opens.
        AND CASE WHEN reference.elected_mandate THEN NOT EXISTS (
            SELECT FROM knowledge.identity_resolution_deferral AS report
            WHERE (report.regional_block_value, report.regional_competition_scope) = (
                knowledge.regional_mandate_block(
                    mention.name_key, mention.institution_key, mention.normalized_title, mention.mandate_start),
                candidate.competition_scope)
              AND report.closed_at IS NULL
        ) ELSE true END
        AND NOT knowledge.regional_mandate_has_reported_competitor(
            candidate.claimant_id, candidate.subject_id, candidate.competition_scope, candidate.evaluated_at)
  );

CREATE OR REPLACE FUNCTION read_model.dated_position_fact_is_public(pair knowledge.dated_official_position_fact)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (read_model.dated_position_has_independent_identity((pair).canonical_id, (pair).alias_id) OR (
      EXISTS (
        SELECT FROM knowledge.identity_publication_link AS published
        JOIN knowledge.identity_candidate AS decision
          ON (decision.claimant_id, decision.subject_id, decision.method) =
             (published.canonical_id, published.alias_id, published.method)
         AND (decision.claim_observation_id, decision.decision_observation_id) =
             ((pair).primary_observation_id, (pair).supporting_observation_id)
        WHERE (published.canonical_id, published.alias_id, published.method) =
            ((pair).canonical_id, (pair).alias_id, 'official_position_affiliation')
          AND (decision.rule_version, decision.state) = (1, 'confirmed')
          AND (
              NOT EXISTS (
                  SELECT FROM knowledge.identity_resolution_deferral AS report
                  WHERE report.regional_block_value IS NOT NULL
                    AND (report.closed_at IS NULL OR report.closed_at > decision.evaluated_at)
              ) OR EXISTS (
                  SELECT FROM read_model.official_position_affiliation_link_evidence AS proof
                  WHERE (proof.claim_observation_id, proof.decision_observation_id) =
                        (decision.claim_observation_id, decision.decision_observation_id)
              )
          )
    )
      AND read_model.identity_link_allows_publication((pair).canonical_id, (pair).alias_id)
    ))
      AND NOT read_model.identity_link_excluded((pair).canonical_id, (pair).alias_id)
      AND EXISTS (
          SELECT
          FROM read_model.graph_edge AS lead
          JOIN read_model.graph_edge AS support ON support.edge_id = (pair).supporting_edge_id
          JOIN ingestion.position_observation AS lead_position ON lead_position.observation_id = lead.observation_id
          JOIN ingestion.position_observation AS support_position ON support_position.observation_id = support.observation_id
          JOIN ingestion.person_observation AS lead_person
              ON (lead_person.batch_id, lead_person.source_entity_id) = (lead_position.batch_id, lead_position.person_key)
          JOIN ingestion.person_observation AS support_person
              ON (support_person.batch_id, support_person.source_entity_id) = (support_position.batch_id, support_position.person_key)
          JOIN ingestion.organization_observation AS lead_organization
              ON (lead_organization.batch_id, lead_organization.source_entity_id) = (lead_position.batch_id, lead_position.organization_key)
          JOIN ingestion.organization_observation AS support_organization
              ON (support_organization.batch_id, support_organization.source_entity_id) = (support_position.batch_id, support_position.organization_key)
          WHERE (lead.edge_id, lead.observation_id, lead.from_id, lead.to_id) =
              ((pair).primary_edge_id, (pair).primary_observation_id, (pair).canonical_id, (pair).organization_anchor_id)
            AND (support.observation_id, support.from_id, support.to_id) =
              ((pair).supporting_observation_id, (pair).alias_id, (pair).organization_alias_id)
            AND read_model.ordinary_graph_edge_is_public(lead)
            AND read_model.ordinary_graph_edge_is_public(support)
            AND NOT EXISTS (
                SELECT FROM ingestion.observation_document AS linked
                JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                WHERE linked.observation_id IN (lead.observation_id, lead_person.observation_id, lead_organization.observation_id,
                                                support.observation_id, support_person.observation_id, support_organization.observation_id)
            )
      );
$$;

CREATE OR REPLACE FUNCTION knowledge.initialize_regional_mandate_deferrals()
RETURNS bigint LANGUAGE plpgsql VOLATILE SET jit = off SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    newly_queued bigint;
BEGIN
    PERFORM pg_advisory_xact_lock(501794120947239668);

    -- Check the indexed stock and reports from earlier runs, including retired competition scopes.
    INSERT INTO knowledge.official_affiliation_recheck (claimant_id)
    SELECT claimant_id
    FROM knowledge.refresh_regional_mandate_deferrals(
        changed_blocks => ARRAY(
            SELECT DISTINCT block_value
            FROM knowledge.reconciliation_candidate_evidence
            WHERE (visibility_scope, target_kind, block_kind) = ('public', 'regional-mandate', 'mention')
        ),
        removed_blocks => ARRAY(
            SELECT DISTINCT regional_block_value
            FROM knowledge.identity_resolution_deferral
            WHERE closed_at IS NULL AND regional_block_value IS NOT NULL
        )
    ) AS affected(claimant_id)
    ON CONFLICT (claimant_id) DO NOTHING;

    GET DIAGNOSTICS newly_queued = ROW_COUNT;
    RETURN newly_queued;
END;
$$;

SELECT knowledge.initialize_regional_mandate_deferrals();
