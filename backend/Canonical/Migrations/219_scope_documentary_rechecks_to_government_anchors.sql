-- The cabinet rules consume live government anchors. A parliamentary proof can
-- hide or restore one before the stored government decision records a transition.
CREATE FUNCTION knowledge.lobbying_government_anchors() RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT coalesce(jsonb_object_agg(grouped.alias_id, grouped.canonical_ids), '{}')
    FROM (
        SELECT alias.id AS alias_id, jsonb_agg(DISTINCT proof.canonical_id ORDER BY proof.canonical_id) AS canonical_ids
        FROM (SELECT DISTINCT hatvp_id FROM knowledge.government_identity_proof) AS declaration
        CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(declaration.hatvp_id) AS proof
        CROSS JOIN LATERAL (VALUES (proof.jorf_id), (proof.hatvp_id)) AS alias(id)
        GROUP BY alias.id
    ) AS grouped;
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_career_input_state()
RETURNS TABLE (accepted_revisions jsonb, scoped_projections jsonb, has_exclusions boolean, other_dependencies jsonb)
LANGUAGE sql STABLE AS $$
    SELECT (SELECT coalesce(jsonb_object_agg(source.key, source.revision), '{}')
            FROM ingestion.source AS source) AS accepted_revisions,
           (SELECT coalesce(jsonb_object_agg(jsonb_build_array(scope.source, scope.scope)::text, scope.revision), '{}')
            FROM knowledge.scope_projection AS scope) AS scoped_projections,
           exclusions.present,
           jsonb_build_object(
               'exclusions', exclusions.present,
               'projected_revisions', (SELECT jsonb_object_agg(projection.source, projection.revision)
                                       FROM knowledge.source_projection AS projection),
               'nominal_transition', (SELECT max(transition.id) FROM knowledge.identity_resolution_transition AS transition
                                      WHERE transition.method = 'nominal_document'),
               'government_anchors', CASE WHEN exclusions.present THEN '{}'::jsonb
                                          ELSE knowledge.lobbying_government_anchors() END,
               'withdrawals', (SELECT jsonb_agg(withdrawal ORDER BY source, scope, external_id)
                               FROM ingestion.withdrawal AS withdrawal
                               WHERE withdrawal.source <> 'hatvp-parliament-proofs' OR exclusions.present),
               'withdrawal_groups', (SELECT jsonb_agg(withdrawal_group ORDER BY source, group_key)
                                     FROM ingestion.withdrawal_group AS withdrawal_group)
           ) AS other_dependencies
    FROM (SELECT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) AS present) AS exclusions;
$$;

CREATE FUNCTION knowledge.stage_lobbying_career_candidates(
    publication_source text, publication_scope text, publication_revision bigint,
    previous_revision bigint, mentions bigint[], government_refresh boolean)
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
        SELECT input.*, coalesce(previous.arbitration_initialized, false) AS arbitration_initialized, coalesce(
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
               -- An anchor can remove a lead before it ever produced a documentary candidate.
               -- Reconcile the complete request set for this kind of change.
               CASE WHEN NOT government_refresh AND scoped AND arbitration_initialized
                    AND NOT EXISTS (SELECT FROM knowledge.lobbying_report_witness_projection
                                    WHERE legal_organization_observation_id IS NULL)
                    AND NOT EXISTS (SELECT FROM unnest(replacements.witnesses) AS report
                                    WHERE report.legal_organization_observation_id IS NULL)
                    THEN ARRAY(SELECT entity_id FROM applicants) END,
               true,
               CASE WHEN NOT government_refresh AND selected.endpoints IS NOT NULL THEN ARRAY(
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
    SELECT * FROM knowledge.stage_lobbying_career_candidates($1, $2, $3, $4, $5, false);
$$;
