CREATE TABLE knowledge.identity_resolution_dependency (
    transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition (id),
    supporting_transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition (id),
    PRIMARY KEY (transition_id, supporting_transition_id),
    CHECK (supporting_transition_id < transition_id)
);

-- Resolve the same public and independent support used to establish the appointment anchor.
-- A government JORF member is backed by the decision on the HATVP filing, not by a second candidate.
CREATE FUNCTION knowledge.cabinet_appointment_identity_inputs(canonical uuid, appointment_id bigint)
RETURNS SETOF bigint LANGUAGE sql STABLE STRICT AS $$
    WITH appointment AS MATERIALIZED (
        SELECT subject_id FROM read_model.nominal_decision
        WHERE observation_id = appointment_id AND subject_id <> canonical
          AND read_model.cabinet_appointment_anchor(subject_id) = canonical
    ), public_support AS MATERIALIZED (
        SELECT proof.* FROM appointment
        CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(canonical, appointment.subject_id, true) AS proof
        WHERE proof.method IN ('nominal_document', 'government_appointment')
    ), inputs AS (
        SELECT method, rule_version, claim_observation_id, decision_observation_id
        FROM public_support WHERE method = 'nominal_document'
        UNION ALL
        SELECT proof.method, proof.rule_version, dossier.dila_observation_id, dossier.hatvp_declaration_observation_id
        FROM public_support AS proof
        JOIN read_model.government_identity_proof AS dossier
            ON (dossier.canonical_id, dossier.alias_id, dossier.dila_observation_id, dossier.jorf_observation_id,
                dossier.reference_id) = (proof.canonical_id, proof.alias_id, proof.claim_observation_id,
                                        proof.decision_observation_id, proof.reference_id)
        WHERE proof.method = 'government_appointment'
    )
    SELECT DISTINCT recorded.id
    FROM inputs
    CROSS JOIN LATERAL knowledge.identity_latest_transition(
        inputs.method, inputs.rule_version, inputs.claim_observation_id, inputs.decision_observation_id) AS recorded
    WHERE recorded.current_state = 'confirmed';
$$;

-- Capture support in the staging statement itself. A VOLATILE function can see
-- a newer accepted edition than its caller's snapshot, even with projections serialized.
CREATE FUNCTION knowledge.stage_lobbying_career_candidates(
    publication_source text, publication_scope text, publication_revision bigint,
    previous_revision bigint, mentions bigint[], government_refresh boolean, scope_government_requests boolean,
    record_identity_dependencies boolean)
RETURNS TABLE (
    evidence knowledge.lobbying_documented_identity_link,
    competition_scope text,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint,
    identity_dependencies bigint[]
)
LANGUAGE sql VOLATILE AS $$
    WITH current_inputs AS MATERIALIZED (
        SELECT jsonb_build_array(publication_source, publication_scope)::text AS scope_key, state.*
        FROM knowledge.lobbying_career_input_state() AS state
    ), changed_government_subjects AS MATERIALIZED (
        SELECT key.alias_id::uuid AS id
        FROM current_inputs AS input
        JOIN knowledge.lobbying_report_projection_state AS previous ON previous.singleton
        CROSS JOIN LATERAL (
            SELECT jsonb_object_keys(previous.other_dependencies -> 'government_anchors')
            UNION
            SELECT jsonb_object_keys(input.other_dependencies -> 'government_anchors')
        ) AS key(alias_id)
        WHERE government_refresh
          AND previous.other_dependencies -> 'government_anchors' -> key.alias_id
              IS DISTINCT FROM input.other_dependencies -> 'government_anchors' -> key.alias_id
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
        UNION
        SELECT decision.claimant_id
        FROM changed_government_subjects AS subject
        JOIN knowledge.identity_candidate AS decision ON decision.subject_id = subject.id
        JOIN knowledge.identity AS applicant ON applicant.id = decision.claimant_id
        WHERE (decision.method, decision.rule_version, decision.state) = ('nominal_document', 2, 'confirmed')
          AND applicant.source = 'hatvp-mobility-opinions'
        UNION
        SELECT (witness.proof).canonical_id
        FROM changed_government_subjects AS subject
        JOIN knowledge.nominal_decision AS decision ON decision.subject_id = subject.id
        JOIN knowledge.lobbying_report_witness_projection AS witness
          ON (witness.proof).cabinet_decision_observation_id = decision.observation_id
    ), assessed AS MATERIALIZED (
        SELECT input.*, coalesce(previous.arbitration_initialized, false) AS arbitration_initialized,
               coalesce(previous.request_keys_initialized, false) AS request_keys_initialized, coalesce(
            NOT input.has_exclusions AND CASE WHEN government_refresh THEN
                previous.accepted_revisions = input.accepted_revisions
                AND previous.scoped_projections = input.scoped_projections
                AND previous.other_dependencies - 'government_anchors' = input.other_dependencies - 'government_anchors'
            ELSE
                publication_source IS NOT NULL AND publication_scope <> ''
                AND EXISTS (SELECT FROM applicants)
                AND NOT EXISTS (SELECT FROM mentioned_people WHERE normalized_name IS NULL)
                AND NOT EXISTS (SELECT FROM knowledge.source_projection AS snapshot WHERE snapshot.source = publication_source)
                AND coalesce((previous.accepted_revisions ->> publication_source)::bigint, 0) + 1 = publication_revision
                AND (input.accepted_revisions ->> publication_source)::bigint = publication_revision
                AND previous.accepted_revisions - publication_source = input.accepted_revisions - publication_source
                AND coalesce((previous.scoped_projections ->> input.scope_key)::bigint, 0) = previous_revision
                AND (input.scoped_projections ->> input.scope_key)::bigint = publication_revision
                AND previous.scoped_projections - input.scope_key = input.scoped_projections - input.scope_key
                AND previous.other_dependencies = input.other_dependencies
            END, false) AS scoped
        FROM current_inputs AS input
        LEFT JOIN knowledge.lobbying_report_projection_state AS previous ON previous.singleton
    ), replacements AS MATERIALIZED (
        SELECT assessed.*, NOT (assessed.scoped AND assessed.arbitration_initialized
                               AND assessed.request_keys_initialized) AS replace_all_request_keys,
               CASE WHEN assessed.scoped THEN ARRAY(
            SELECT ROW(report.*)::knowledge.lobbying_report_witness
            FROM applicants
            CROSS JOIN LATERAL knowledge.lobbying_mobility_report_candidates(applicants.entity_id) AS report
        ) ELSE ARRAY(
            SELECT ROW(report.*)::knowledge.lobbying_report_witness
            FROM knowledge.lobbying_mobility_report_candidates() AS report
        ) END AS witnesses
        FROM assessed
    ), requested_leads AS MATERIALIZED (
        SELECT lead.* FROM replacements
        CROSS JOIN LATERAL knowledge.lobbying_mobility_leads() AS lead
        WHERE replace_all_request_keys
        UNION ALL
        SELECT lead.* FROM replacements CROSS JOIN applicants
        CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.entity_id) AS lead
        WHERE government_refresh AND NOT replace_all_request_keys
    ), replacement_request_keys AS MATERIALIZED (
        SELECT lead.canonical_id AS applicant_id, array_agg(DISTINCT key.value ORDER BY key.value) AS keys
        FROM requested_leads AS lead
        CROSS JOIN LATERAL (VALUES (ROW(
            lead.siren, encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex'),
            knowledge.employer_affiliation_request_key(lead.plan_key, lead.siren, lead.website_origin,
                lead.registry_title, lead.proposed_title, lead.legal_organization_observation_id)
        )::knowledge.lobbying_mobility_request_key)) AS key(value)
        GROUP BY lead.canonical_id
    ), affected_request_keys AS MATERIALIZED (
        -- The previous keys still need reconciliation when an applicant no longer has a lead.
        SELECT key FROM replacements
        JOIN knowledge.lobbying_mobility_request_projection AS previous
          ON previous.applicant_id IN (SELECT entity_id FROM applicants)
        CROSS JOIN LATERAL unnest(previous.keys) AS key
        WHERE government_refresh AND NOT replace_all_request_keys
        UNION
        SELECT key FROM replacements CROSS JOIN replacement_request_keys AS current
        CROSS JOIN LATERAL unnest(current.keys) AS key
        WHERE government_refresh AND NOT replace_all_request_keys
    ), removed_request_keys AS (
        DELETE FROM knowledge.lobbying_mobility_request_projection AS previous USING replacements
        WHERE (replace_all_request_keys OR (government_refresh AND previous.applicant_id IN (SELECT entity_id FROM applicants)))
          AND NOT EXISTS (SELECT FROM replacement_request_keys AS current WHERE current.applicant_id = previous.applicant_id)
    ), saved_request_keys AS (
        INSERT INTO knowledge.lobbying_mobility_request_projection AS previous (applicant_id, keys)
        SELECT applicant_id, keys FROM replacement_request_keys
        ON CONFLICT (applicant_id) DO UPDATE SET keys = EXCLUDED.keys
        WHERE previous.keys IS DISTINCT FROM EXCLUDED.keys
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
             employer_request_sirens, request_keys_initialized, government_request_keys)
        SELECT accepted_revisions, scoped_projections, other_dependencies,
               CASE WHEN scoped AND arbitration_initialized
                    AND (NOT government_refresh OR (scope_government_requests AND NOT replace_all_request_keys))
                    AND NOT EXISTS (SELECT FROM knowledge.lobbying_report_witness_projection
                                    WHERE legal_organization_observation_id IS NULL)
                    AND NOT EXISTS (SELECT FROM unnest(replacements.witnesses) AS report
                                    WHERE report.legal_organization_observation_id IS NULL)
                    THEN ARRAY(SELECT entity_id FROM applicants) END,
               true,
               CASE WHEN selected.endpoints IS NOT NULL
                    AND (NOT government_refresh OR (scope_government_requests AND NOT replace_all_request_keys)) THEN ARRAY(
                   SELECT (candidate).siren FROM changed_candidates WHERE (candidate).siren IS NOT NULL
                   UNION SELECT (key).siren FROM affected_request_keys AS keys(key)
                   ORDER BY 1
               ) END,
               true,
               CASE WHEN government_refresh AND scope_government_requests AND NOT replace_all_request_keys THEN ARRAY(
                   SELECT key FROM affected_request_keys AS keys(key)
               ) END
        FROM replacements CROSS JOIN selected
        ON CONFLICT (singleton) DO UPDATE SET
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants, arbitration_initialized,
             employer_request_sirens, request_keys_initialized, government_request_keys) =
            (EXCLUDED.accepted_revisions, EXCLUDED.scoped_projections, EXCLUDED.other_dependencies,
             EXCLUDED.scoped_applicants, EXCLUDED.arbitration_initialized, EXCLUDED.employer_request_sirens,
             EXCLUDED.request_keys_initialized, EXCLUDED.government_request_keys)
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
           (candidate).branch_relationship_observation_id,
           CASE WHEN record_identity_dependencies
                  AND ((candidate).evidence).cabinet_decision_observation_id IS NOT NULL
                  AND NOT knowledge.is_lobbying_attested_employment(((candidate).evidence).publisher_position_observation_id)
                THEN ARRAY(SELECT knowledge.cabinet_appointment_identity_inputs(
                    ((candidate).evidence).canonical_id, ((candidate).evidence).cabinet_decision_observation_id))
                ELSE '{}'::bigint[] END
    FROM results;
$$;

-- Older workers keep the same return type and use the same arbitration.
CREATE OR REPLACE FUNCTION knowledge.stage_lobbying_career_candidates(
    publication_source text, publication_scope text, publication_revision bigint,
    previous_revision bigint, mentions bigint[], government_refresh boolean, scope_government_requests boolean)
RETURNS TABLE (
    evidence knowledge.lobbying_documented_identity_link,
    competition_scope text,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql VOLATILE AS $$
    SELECT staged.evidence, staged.competition_scope, staged.planned_position_observation_id,
           staged.planned_organization_observation_id, staged.legal_organization_observation_id,
           staged.branch_relationship_observation_id
    FROM knowledge.stage_lobbying_career_candidates($1, $2, $3, $4, $5, $6, $7, false) AS staged;
$$;
