-- Record the applicants examined by this staging step for the request reconciliation.
ALTER TABLE knowledge.lobbying_report_projection_state ADD COLUMN scoped_applicants uuid[];

CREATE FUNCTION knowledge.lobbying_career_input_state()
RETURNS TABLE (accepted_revisions jsonb, scoped_projections jsonb, has_exclusions boolean, other_dependencies jsonb)
LANGUAGE sql STABLE AS $$
    SELECT (SELECT coalesce(jsonb_object_agg(source.key, source.revision), '{}')
            FROM ingestion.source AS source) AS accepted_revisions,
           (SELECT coalesce(jsonb_object_agg(jsonb_build_array(scope.source, scope.scope)::text, scope.revision), '{}')
            FROM knowledge.scope_projection AS scope) AS scoped_projections,
           exclusions.present,
           jsonb_build_array(exclusions.present, jsonb_build_array(
               (SELECT jsonb_object_agg(projection.source, projection.revision)
                FROM knowledge.source_projection AS projection),
               (SELECT max(transition.id) FROM knowledge.identity_resolution_transition AS transition
                WHERE transition.method IN ('nominal_document', 'government_appointment')),
               (SELECT jsonb_agg(withdrawal ORDER BY source, scope, external_id) FROM ingestion.withdrawal AS withdrawal),
               (SELECT jsonb_agg(withdrawal_group ORDER BY source, group_key)
                FROM ingestion.withdrawal_group AS withdrawal_group)
           )) AS other_dependencies
    FROM (SELECT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) AS present) AS exclusions;
$$;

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
        SELECT input.*, coalesce(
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
    ), recorded AS (
        INSERT INTO knowledge.lobbying_report_projection_state
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants)
        SELECT accepted_revisions, scoped_projections, other_dependencies,
               -- Search still considers incomplete report rivals that identity resolution discards.
               CASE WHEN scoped
                    AND NOT EXISTS (SELECT FROM knowledge.lobbying_report_witness_projection
                                    WHERE legal_organization_observation_id IS NULL)
                    AND NOT EXISTS (SELECT FROM unnest(replacements.witnesses) AS report
                                    WHERE report.legal_organization_observation_id IS NULL)
                    THEN ARRAY(SELECT entity_id FROM applicants) END
        FROM replacements
        ON CONFLICT (singleton) DO UPDATE SET
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants) =
            (EXCLUDED.accepted_revisions, EXCLUDED.scoped_projections, EXCLUDED.other_dependencies, EXCLUDED.scoped_applicants)
    )
    -- Arbitration uses the newly generated rows and the untouched part of the same snapshot.
    SELECT composed.*
    FROM replacements
    CROSS JOIN LATERAL knowledge.lobbying_documented_candidates_from_reports(
        CASE WHEN replacements.scoped THEN replacements.witnesses || ARRAY(
            SELECT ROW(witness.proof, witness.planned_position_observation_id, witness.planned_organization_observation_id,
                       witness.legal_organization_observation_id, witness.branch_relationship_observation_id)
                ::knowledge.lobbying_report_witness
            FROM knowledge.lobbying_report_witness_projection AS witness
            WHERE (witness.proof).canonical_id NOT IN (SELECT entity_id FROM applicants)
        ) ELSE replacements.witnesses END
    ) AS composed;
$$;

CREATE FUNCTION knowledge.refresh_staged_professional_affiliation_search_requests(
    candidates knowledge.lobbying_documented_candidate[], affected_applicants uuid[])
RETURNS void LANGUAGE sql VOLATILE AS $$
    WITH scoped_stage AS MATERIALIZED (
        SELECT stage.scoped_applicants
        FROM knowledge.lobbying_report_projection_state AS stage
        CROSS JOIN knowledge.lobbying_career_input_state() AS current
        WHERE stage.singleton AND stage.scoped_applicants IS NOT NULL AND NOT current.has_exclusions
          AND (stage.accepted_revisions, stage.scoped_projections, stage.other_dependencies) =
              (current.accepted_revisions, current.scoped_projections, current.other_dependencies)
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
    ELSE knowledge.refresh_professional_affiliation_search_requests() END;
$$;
