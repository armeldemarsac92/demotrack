-- An active exclusion makes interim changes to the identity graph relevant to live requests.
CREATE OR REPLACE FUNCTION knowledge.lobbying_employer_request_scope()
RETURNS TABLE (sirens text[], stage_is_current boolean)
LANGUAGE sql STABLE AS $$
    SELECT CASE WHEN checked.stage_is_current THEN checked.employer_request_sirens END, checked.stage_is_current
    FROM (
        SELECT stage.employer_request_sirens,
               coalesce(NOT current.has_exclusions AND
                   (stage.accepted_revisions, stage.scoped_projections, stage.other_dependencies) =
                   (current.accepted_revisions, current.scoped_projections, current.other_dependencies),
                   false
               ) AS stage_is_current
        FROM knowledge.lobbying_career_input_state() AS current
        LEFT JOIN knowledge.lobbying_report_projection_state AS stage ON stage.singleton
    ) AS checked;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[])
RETURNS void LANGUAGE sql VOLATILE AS $$
    WITH request_scope AS MATERIALIZED (
        SELECT * FROM knowledge.lobbying_employer_request_scope()
    ), current_stage AS MATERIALIZED (
        SELECT stage.scoped_applicants
        FROM knowledge.lobbying_report_projection_state AS stage CROSS JOIN request_scope
        WHERE stage.singleton AND stage.arbitration_initialized AND request_scope.stage_is_current
    ), scoped_stage AS MATERIALIZED (
        SELECT scoped_applicants FROM current_stage WHERE scoped_applicants IS NOT NULL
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
        ARRAY(
            SELECT ROW(need.*)::knowledge.professional_affiliation_search_need
            FROM knowledge.professional_affiliation_search_needs(
                CASE WHEN EXISTS (SELECT FROM current_stage) THEN ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documentary_candidate_projection
                ) ELSE ARRAY(
                    SELECT candidate FROM knowledge.lobbying_documented_candidate AS candidate
                ) END, NULL
            ) AS need
        ), NULL, NULL
    ) END;
$$;
