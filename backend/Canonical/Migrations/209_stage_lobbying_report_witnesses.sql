-- Keep raw report witnesses, including pieces that do not survive arbitration.
CREATE TABLE knowledge.lobbying_report_witness_projection (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    proof knowledge.lobbying_documented_identity_link NOT NULL,
    planned_position_observation_id bigint NOT NULL,
    planned_organization_observation_id bigint NOT NULL,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
);
CREATE INDEX lobbying_report_witness_claimant_idx
    ON knowledge.lobbying_report_witness_projection (((proof).canonical_id));

CREATE TABLE knowledge.lobbying_report_projection_state (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    accepted_revisions jsonb NOT NULL,
    scoped_projections jsonb NOT NULL,
    other_dependencies jsonb NOT NULL
);

-- The projector holds the shared identity resolution lock before staging.
CREATE FUNCTION knowledge.stage_lobbying_career_candidates(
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
        SELECT jsonb_build_array(publication_source, publication_scope)::text AS scope_key,
               (SELECT coalesce(jsonb_object_agg(source.key, source.revision), '{}')
                FROM ingestion.source AS source) AS accepted_revisions,
               (SELECT coalesce(jsonb_object_agg(jsonb_build_array(scope.source, scope.scope)::text, scope.revision), '{}')
                FROM knowledge.scope_projection AS scope) AS scoped_projections,
               EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) AS has_exclusions,
               jsonb_build_array(
                   (SELECT jsonb_object_agg(projection.source, projection.revision)
                    FROM knowledge.source_projection AS projection),
                   (SELECT max(transition.id) FROM knowledge.identity_resolution_transition AS transition
                    WHERE transition.method IN ('nominal_document', 'government_appointment')),
                   (SELECT jsonb_agg(withdrawal ORDER BY source, scope, external_id) FROM ingestion.withdrawal AS withdrawal),
                   (SELECT jsonb_agg(withdrawal_group ORDER BY source, group_key)
                    FROM ingestion.withdrawal_group AS withdrawal_group)
               ) AS dependencies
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
            AND previous.other_dependencies = jsonb_build_array(input.has_exclusions, input.dependencies),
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
            (accepted_revisions, scoped_projections, other_dependencies)
        SELECT accepted_revisions, scoped_projections, jsonb_build_array(has_exclusions, dependencies)
        FROM replacements
        ON CONFLICT (singleton) DO UPDATE SET
            (accepted_revisions, scoped_projections, other_dependencies) =
            (EXCLUDED.accepted_revisions, EXCLUDED.scoped_projections, EXCLUDED.other_dependencies)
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
