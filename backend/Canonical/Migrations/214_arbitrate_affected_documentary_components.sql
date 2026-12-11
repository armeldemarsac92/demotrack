CREATE TABLE knowledge.lobbying_documentary_input_projection (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    witness knowledge.lobbying_documentary_input NOT NULL,
    canonical_id uuid GENERATED ALWAYS AS (((witness).proof).canonical_id) STORED NOT NULL
);
CREATE INDEX ON knowledge.lobbying_documentary_input_projection (canonical_id);

CREATE TABLE knowledge.lobbying_documentary_candidate_projection (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    candidate knowledge.lobbying_documented_candidate NOT NULL,
    canonical_id uuid GENERATED ALWAYS AS ((candidate).canonical_id) STORED NOT NULL
);
CREATE INDEX ON knowledge.lobbying_documentary_candidate_projection (canonical_id);

ALTER TABLE knowledge.lobbying_report_projection_state
    ADD COLUMN arbitration_initialized boolean NOT NULL DEFAULT false;

CREATE FUNCTION knowledge.lobbying_documentary_affected_endpoints(
    previous knowledge.lobbying_documentary_input[], updated knowledge.lobbying_documentary_input[])
RETURNS uuid[] LANGUAGE sql IMMUTABLE AS $$
    WITH RECURSIVE earlier AS MATERIALIZED (
        SELECT witness FROM unnest(previous) AS witness
    ), later AS MATERIALIZED (
        SELECT witness FROM unnest(updated) AS witness
    ), changed AS (
        (SELECT witness FROM earlier EXCEPT ALL SELECT witness FROM later)
        UNION ALL
        (SELECT witness FROM later EXCEPT ALL SELECT witness FROM earlier)
    ), pairs AS MATERIALIZED (
        SELECT ((witness).proof).canonical_id AS canonical_id, ((witness).proof).alias_id AS alias_id
        FROM (SELECT witness FROM earlier UNION ALL SELECT witness FROM later) AS all_witnesses
    ), edges AS MATERIALIZED (
        SELECT canonical_id AS endpoint, alias_id AS peer FROM pairs
        UNION
        SELECT alias_id, canonical_id FROM pairs
    ), seeds AS (
        SELECT ((witness).proof).canonical_id AS id FROM changed
        UNION
        SELECT ((witness).proof).alias_id AS id FROM changed
    ), affected(id) AS (
        SELECT seeds.id FROM seeds
        UNION
        SELECT edges.peer FROM affected JOIN edges ON edges.endpoint = affected.id
    )
    SELECT ARRAY(SELECT id FROM affected);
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
    ), recorded AS (
        INSERT INTO knowledge.lobbying_report_projection_state
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants, arbitration_initialized)
        SELECT accepted_revisions, scoped_projections, other_dependencies,
               -- Search still considers incomplete report rivals that identity resolution discards.
               CASE WHEN scoped
                    AND NOT EXISTS (SELECT FROM knowledge.lobbying_report_witness_projection
                                    WHERE legal_organization_observation_id IS NULL)
                    AND NOT EXISTS (SELECT FROM unnest(replacements.witnesses) AS report
                                    WHERE report.legal_organization_observation_id IS NULL)
                    THEN ARRAY(SELECT entity_id FROM applicants) END,
               true
        FROM replacements
        ON CONFLICT (singleton) DO UPDATE SET
            (accepted_revisions, scoped_projections, other_dependencies, scoped_applicants, arbitration_initialized) =
            (EXCLUDED.accepted_revisions, EXCLUDED.scoped_projections, EXCLUDED.other_dependencies,
             EXCLUDED.scoped_applicants, EXCLUDED.arbitration_initialized)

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

INSERT INTO knowledge.identity_proof_recheck (requested)
SELECT true
WHERE EXISTS (SELECT FROM knowledge.lobbying_report_projection_state)
ON CONFLICT DO NOTHING;
