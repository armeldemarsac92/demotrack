ALTER TABLE knowledge.lobbying_report_projection_state ADD COLUMN employer_request_sirens text[];

CREATE OR REPLACE FUNCTION knowledge.stage_lobbying_career_candidates(
    publication_source text, publication_scope text, publication_revision bigint,
    previous_revision bigint, mentions bigint[])
RETURNS TABLE (
    evidence knowledge.lobbying_documented_identity_link,
    competition_scope text,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql VOLATILE AS $$
    WITH current_inputs AS MATERIALIZED (
        SELECT jsonb_build_array(publication_source, publication_scope)::text AS scope_key, state.*
        FROM knowledge.lobbying_career_input_state() AS state
    ), mentioned_people AS MATERIALIZED (
        SELECT mentioned.normalized_name
        FROM ingestion.position_observation AS role
        LEFT JOIN ingestion.person_observation AS mentioned
            ON (mentioned.batch_id, mentioned.source_entity_id) = (role.batch_id, role.person_key)
        WHERE role.observation_id = ANY(mentions)
    ), applicants AS MATERIALIZED (
        SELECT applicant.entity_id
        FROM mentioned_people
        JOIN read_model.projected_identity AS applicant USING (normalized_name)
        WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        UNION
        SELECT (witness.proof).canonical_id
        FROM knowledge.lobbying_report_witness_projection AS witness
        WHERE (witness.proof).publisher_position_observation_id = ANY(mentions)
    ), assessed AS MATERIALIZED (
        -- Reuse is safe when this publication is the sole change to accepted and projected editions.
        SELECT input.*, coalesce(previous.arbitration_initialized, false) AS arbitration_initialized, coalesce(
            publication_source IS NOT NULL AND publication_scope <> '' AND NOT input.has_exclusions
            AND EXISTS (SELECT FROM applicants)
            AND NOT EXISTS (SELECT FROM mentioned_people WHERE normalized_name IS NULL)
            AND NOT EXISTS (SELECT FROM knowledge.source_projection AS snapshot WHERE snapshot.source = publication_source)
            AND coalesce((previous.accepted_revisions ->> publication_source)::bigint, 0) + 1 = publication_revision
            AND (input.accepted_revisions ->> publication_source)::bigint = publication_revision
            AND previous.accepted_revisions - publication_source = input.accepted_revisions - publication_source
            AND coalesce((previous.scoped_projections ->> input.scope_key)::bigint, 0) = previous_revision
            AND (input.scoped_projections ->> input.scope_key)::bigint = publication_revision
            AND previous.scoped_projections - input.scope_key = input.scoped_projections - input.scope_key
            AND previous.other_dependencies = input.other_dependencies,
            false) AS scoped
        FROM current_inputs AS input
        LEFT JOIN knowledge.lobbying_report_projection_state AS previous ON previous.singleton
    ), replacements AS MATERIALIZED (
        SELECT assessed.*, CASE WHEN assessed.scoped THEN ARRAY(
            SELECT ROW(report.*)::knowledge.lobbying_report_witness
            FROM applicants
            CROSS JOIN LATERAL knowledge.lobbying_mobility_report_candidates(applicants.entity_id) AS report
        ) ELSE ARRAY(
            SELECT ROW(report.*)::knowledge.lobbying_report_witness
            FROM knowledge.lobbying_mobility_report_candidates() AS report
        ) END AS witnesses
        FROM assessed
    ), removed AS (
        DELETE FROM knowledge.lobbying_report_witness_projection AS witness USING replacements
        WHERE NOT replacements.scoped OR (witness.proof).canonical_id IN (SELECT entity_id FROM applicants)
    ), saved AS (
        INSERT INTO knowledge.lobbying_report_witness_projection (
            proof, planned_position_observation_id, planned_organization_observation_id,
            legal_organization_observation_id, branch_relationship_observation_id)
        SELECT report.*
        FROM replacements
        CROSS JOIN LATERAL unnest(replacements.witnesses) AS report
    ), collected AS MATERIALIZED (
        -- Apply cross-provider precedence before comparing inputs. Its effects then appear in the delta.
        SELECT replacements.scoped AND replacements.arbitration_initialized AS reuse, ARRAY(
            SELECT witness
            FROM knowledge.lobbying_documentary_inputs(
                CASE WHEN replacements.scoped THEN replacements.witnesses || ARRAY(
                    SELECT ROW(witness.proof, witness.planned_position_observation_id, witness.planned_organization_observation_id,
                               witness.legal_organization_observation_id, witness.branch_relationship_observation_id)
                        ::knowledge.lobbying_report_witness
                    FROM knowledge.lobbying_report_witness_projection AS witness
                    WHERE (witness.proof).canonical_id NOT IN (SELECT entity_id FROM applicants)
                ) ELSE replacements.witnesses END
            ) AS witness
        ) AS witnesses
        FROM replacements
    ), affected AS MATERIALIZED (
        SELECT witnesses, CASE WHEN reuse THEN knowledge.lobbying_documentary_affected_endpoints(
            ARRAY(SELECT witness FROM knowledge.lobbying_documentary_input_projection),
            witnesses
        ) END AS endpoints
        FROM collected
    ), selected AS MATERIALIZED (
        SELECT affected.endpoints, ARRAY(
            SELECT witness FROM unnest(affected.witnesses) AS witness
            WHERE affected.endpoints IS NULL OR (witness.proof).canonical_id = ANY(affected.endpoints)
        ) AS witnesses
        FROM affected
    ), recomposed AS MATERIALIZED (
        SELECT ROW((result.evidence).*, result.*)::knowledge.lobbying_documented_candidate AS candidate
        FROM selected
        CROSS JOIN LATERAL knowledge.arbitrate_lobbying_documentary_candidates(selected.witnesses) AS result
    ), previous_candidates AS MATERIALIZED (
        SELECT previous.candidate
        FROM selected
        JOIN knowledge.lobbying_documentary_candidate_projection AS previous
          ON previous.canonical_id = ANY(selected.endpoints)
    ), changed_candidates AS (
        -- Both sides matter when eligibility or arbitration removes a proof.
        (SELECT candidate FROM previous_candidates EXCEPT ALL SELECT candidate FROM recomposed)
        UNION ALL
        (SELECT candidate FROM recomposed EXCEPT ALL SELECT candidate FROM previous_candidates)
    ), recorded AS (
        INSERT INTO knowledge.lobbying_report_projection_state
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants, arbitration_initialized,
             employer_request_sirens)
        SELECT accepted_revisions, scoped_projections, other_dependencies,
               -- Search still considers incomplete report rivals that identity resolution discards.
               CASE WHEN scoped AND arbitration_initialized
                    AND NOT EXISTS (SELECT FROM knowledge.lobbying_report_witness_projection
                                    WHERE legal_organization_observation_id IS NULL)
                    AND NOT EXISTS (SELECT FROM unnest(replacements.witnesses) AS report
                                    WHERE report.legal_organization_observation_id IS NULL)
                    THEN ARRAY(SELECT entity_id FROM applicants) END,
               true,
               CASE WHEN selected.endpoints IS NOT NULL THEN ARRAY(
                   SELECT DISTINCT (candidate).siren AS siren
                   FROM changed_candidates
                   WHERE (candidate).siren IS NOT NULL
                   ORDER BY siren
               ) END
        FROM replacements CROSS JOIN selected
        ON CONFLICT (singleton) DO UPDATE SET
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants, arbitration_initialized,
             employer_request_sirens) =
            (EXCLUDED.accepted_revisions, EXCLUDED.scoped_projections, EXCLUDED.other_dependencies,
             EXCLUDED.scoped_applicants, EXCLUDED.arbitration_initialized, EXCLUDED.employer_request_sirens)
    ), removed_inputs AS (
        DELETE FROM knowledge.lobbying_documentary_input_projection AS previous USING selected
        WHERE selected.endpoints IS NULL OR previous.canonical_id = ANY(selected.endpoints)
    ), saved_inputs AS (
        INSERT INTO knowledge.lobbying_documentary_input_projection (witness)
        SELECT witness FROM selected CROSS JOIN LATERAL unnest(selected.witnesses) AS witness
    ), removed_candidates AS (
        DELETE FROM knowledge.lobbying_documentary_candidate_projection AS previous USING selected
        WHERE selected.endpoints IS NULL OR previous.canonical_id = ANY(selected.endpoints)
    ), saved_candidates AS (
        INSERT INTO knowledge.lobbying_documentary_candidate_projection (candidate)
        SELECT candidate FROM recomposed
    ), results AS (
        SELECT candidate FROM recomposed
        UNION ALL
        SELECT previous.candidate
        FROM selected
        JOIN knowledge.lobbying_documentary_candidate_projection AS previous
          ON selected.endpoints IS NOT NULL AND previous.canonical_id <> ALL(selected.endpoints)
    )
    SELECT (candidate).evidence, (candidate).competition_scope, (candidate).planned_position_observation_id,
           (candidate).planned_organization_observation_id, (candidate).legal_organization_observation_id,
           (candidate).branch_relationship_observation_id
    FROM results;
$$;

CREATE FUNCTION knowledge.lobbying_employer_request_scope()
RETURNS TABLE (sirens text[], stage_is_current boolean)
LANGUAGE sql STABLE AS $$
    SELECT CASE WHEN checked.stage_is_current THEN checked.employer_request_sirens END, checked.stage_is_current
    FROM (
        SELECT stage.employer_request_sirens,
               coalesce(
                   (stage.accepted_revisions, stage.scoped_projections, stage.other_dependencies) =
                   (current.accepted_revisions, current.scoped_projections, current.other_dependencies),
                   false
               ) AS stage_is_current
        FROM knowledge.lobbying_career_input_state() AS current
        LEFT JOIN knowledge.lobbying_report_projection_state AS stage ON stage.singleton
    ) AS checked;
$$;

CREATE FUNCTION knowledge.lobbying_roster_names_for_sirens(sirens text[])
RETURNS TABLE (normalized_name text)
LANGUAGE sql STABLE AS $$
    SELECT DISTINCT person.normalized_name
    FROM unnest(sirens) AS company(siren)
    JOIN read_model.projected_identity AS registry ON registry.source = 'lobbying' AND registry.kind = 'organization'
        AND registry.source_entity_id = 'lobbying:org:SIREN:' || company.siren
    JOIN read_model.projected_position AS roster ON roster.organization_id = registry.entity_id
        AND (roster.source, roster.revision, roster.document_id) = (registry.source, registry.revision, registry.document_id)
    JOIN read_model.projected_identity AS person ON person.entity_id = roster.person_id AND person.kind = 'person'
        AND (person.source, person.revision, person.document_id) = (roster.source, roster.revision, roster.document_id);
$$;

CREATE FUNCTION knowledge.employer_affiliation_request_key(
    plan_key text, siren text, website_origin text, registry_title text, proposed_title text,
    legal_organization_observation_id bigint)
RETURNS text
LANGUAGE sql IMMUTABLE AS $$
    SELECT CASE WHEN website_origin ~ '^https?://[^/]+$'
                     AND (registry_title = proposed_title OR legal_organization_observation_id IS NOT NULL)
                THEN encode(sha256(convert_to(jsonb_build_array(plan_key, siren, website_origin)::text, 'UTF8')), 'hex')
           END;
$$;

CREATE OR REPLACE VIEW knowledge.employer_affiliation_lookup AS
SELECT lookup.request_key, lead.*
FROM knowledge.lobbying_mobility_leads() AS lead
CROSS JOIN LATERAL (
    SELECT knowledge.employer_affiliation_request_key(
        lead.plan_key, lead.siren, lead.website_origin, lead.registry_title, lead.proposed_title,
        lead.legal_organization_observation_id) AS request_key
) AS lookup
WHERE lookup.request_key IS NOT NULL;

CREATE OR REPLACE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[])
RETURNS void LANGUAGE sql VOLATILE AS $$
    WITH request_scope AS MATERIALIZED (
        SELECT * FROM knowledge.lobbying_employer_request_scope()
    ), scoped_stage AS MATERIALIZED (
        SELECT stage.scoped_applicants
        FROM knowledge.lobbying_report_projection_state AS stage CROSS JOIN request_scope
        WHERE stage.singleton AND stage.arbitration_initialized AND stage.scoped_applicants IS NOT NULL
          AND request_scope.stage_is_current
    ), invalidated AS (
        -- The next publication must reconcile every key after a live refresh on newer inputs.
        UPDATE knowledge.lobbying_report_projection_state
        SET arbitration_initialized = false, scoped_applicants = NULL, employer_request_sirens = NULL
        WHERE singleton AND EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
    ), applicants AS MATERIALIZED (
        SELECT DISTINCT applicant.id
        FROM scoped_stage AS stage
        CROSS JOIN LATERAL unnest(stage.scoped_applicants || affected_applicants) AS applicant(id)
    ), leads AS MATERIALIZED (
        SELECT lead.normalized_name, lead.siren
        FROM applicants
        CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.id) AS lead
    ), keys AS MATERIALIZED (
        SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex') AS request_key, true AS by_person
        FROM leads AS lead
        UNION SELECT siren, false FROM leads
        UNION
        -- A worker can report a temporarily unavailable lead without an evidence change.
        SELECT request.request_key, request.kind <> 'groupe-sos-news'
        FROM knowledge.enrichment_request AS request
        WHERE request.kind IN ('senate-affiliation-search', 'assemblee-affiliation-search', 'groupe-sos-news')
          AND request.documentary_input IS NOT NULL
          AND request.outcome = 'lead-unavailable' AND request.lease_token IS NULL AND request.next_attempt_at IS NULL
          AND EXISTS (SELECT FROM scoped_stage)
    ), roster_names AS MATERIALIZED (
        SELECT DISTINCT person.normalized_name
        FROM keys
        JOIN read_model.projected_identity AS registry ON registry.source = 'lobbying' AND registry.kind = 'organization'
            AND registry.source_entity_id = 'lobbying:org:SIREN:' || keys.request_key
        JOIN read_model.projected_position AS roster ON roster.organization_id = registry.entity_id
            AND (roster.source, roster.revision, roster.document_id) = (registry.source, registry.revision, registry.document_id)
        JOIN read_model.projected_identity AS person ON person.entity_id = roster.person_id AND person.kind = 'person'
           AND (person.source, person.revision, person.document_id) = (roster.source, roster.revision, roster.document_id)
        WHERE NOT keys.by_person
    ), contributors AS MATERIALIZED (
        SELECT applicant.entity_id
        FROM read_model.projected_identity AS applicant
        JOIN keys ON keys.by_person AND keys.request_key = encode(sha256(convert_to(applicant.normalized_name, 'UTF8')), 'hex')
        WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        UNION
        SELECT applicant.entity_id
        FROM roster_names AS roster
        JOIN read_model.projected_identity AS applicant USING (normalized_name)
        WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
    )
    SELECT CASE WHEN EXISTS (SELECT FROM scoped_stage) THEN
        knowledge.reconcile_professional_affiliation_search_requests(
            ARRAY(SELECT ROW(need.*)::knowledge.professional_affiliation_search_need
                  FROM knowledge.professional_affiliation_search_needs(
                      candidates, ARRAY(SELECT entity_id FROM contributors)) AS need),
            ARRAY(SELECT request_key FROM keys WHERE by_person),
            ARRAY(SELECT request_key FROM keys WHERE NOT by_person)
        )
    ELSE knowledge.reconcile_professional_affiliation_search_requests(
        ARRAY(SELECT need FROM knowledge.professional_affiliation_search_need AS need), NULL, NULL
    ) END;
$$;
