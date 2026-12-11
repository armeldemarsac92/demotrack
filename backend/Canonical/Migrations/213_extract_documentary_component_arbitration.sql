CREATE TYPE knowledge.lobbying_documentary_input AS (
    proof knowledge.lobbying_documented_identity_link,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint,
    attested_employment boolean,
    publisher_is_canonical boolean
);

CREATE FUNCTION knowledge.lobbying_documentary_inputs(reports knowledge.lobbying_report_witness[])
RETURNS SETOF knowledge.lobbying_documentary_input
LANGUAGE sql STABLE AS $$
WITH attested AS MATERIALIZED (
    SELECT lead.proof FROM knowledge.lobbying_attested_employment_leads() AS lead
    WHERE (lead.proof).publisher_organization_observation_id IS NOT NULL
), reports AS MATERIALIZED (
    SELECT * FROM unnest($1)
), fallback AS MATERIALIZED (
    SELECT ROW(previous.*)::knowledge.lobbying_documented_identity_link AS proof,
           NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id
    FROM (
        SELECT * FROM knowledge.lobbying_documented_association_candidates()
        UNION
        SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
    ) AS previous
    WHERE read_model.lobbying_documented_proof_visible(ROW(previous.*)::knowledge.lobbying_documented_identity_link)
    UNION ALL
    SELECT * FROM reports
    UNION ALL
    SELECT employer.*, NULL::bigint FROM knowledge.lobbying_employer_affiliation_candidates() AS employer
    WHERE NOT EXISTS (
        SELECT FROM reports AS report
        WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
              (employer.planned_position_observation_id, (employer.proof).registry_position_observation_id)
    )
), evidence AS MATERIALIZED (
    SELECT attested.proof, NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id,
           true AS attested_employment
    FROM attested
    UNION ALL
    SELECT fallback.*, false AS attested_employment FROM fallback
    -- Keep independent contenders and the report or employer alias. Replace only
    -- the fallback for the same applicant, signed appointment and named roster row.
    WHERE NOT EXISTS (
        SELECT FROM attested AS exact
        WHERE ((exact.proof).canonical_id, (exact.proof).alias_id, (exact.proof).cabinet_decision_observation_id,
               (exact.proof).registry_position_observation_id) =
              ((fallback.proof).canonical_id, (fallback.proof).alias_id, (fallback.proof).cabinet_decision_observation_id,
               (fallback.proof).registry_position_observation_id)
    )
)
SELECT evidence.*, EXISTS (
    SELECT FROM knowledge.identity_evidence AS publisher
    WHERE publisher.observation_id = (evidence.proof).publisher_person_observation_id
      AND publisher.entity_id = (evidence.proof).canonical_id
) AS publisher_is_canonical
FROM evidence;
$$;

CREATE FUNCTION knowledge.arbitrate_lobbying_documentary_candidates(inputs knowledge.lobbying_documentary_input[])
RETURNS TABLE (
    evidence knowledge.lobbying_documented_identity_link,
    competition_scope text,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql STABLE AS $$
WITH visible AS (
    SELECT evidence.*, count(*) OVER (PARTITION BY (proof).canonical_id, (proof).alias_id) AS pair_proofs
    FROM unnest($1) AS evidence
    WHERE (proof).canonical_id <> (proof).alias_id
), distinct_pairs AS MATERIALIZED (
    SELECT visible.*, knowledge.lobbying_documentary_competition_scope(proof) AS competition_scope FROM visible
    WHERE pair_proofs = 1 AND NOT EXISTS (
        SELECT FROM visible AS duplicate
        WHERE duplicate.pair_proofs > 1 AND (
            (duplicate.proof).alias_id = (visible.proof).alias_id OR (
                (duplicate.proof).canonical_id = (visible.proof).canonical_id AND
                knowledge.lobbying_documentary_competition_scope(duplicate.proof) =
                    knowledge.lobbying_documentary_competition_scope(visible.proof)
            )
        )
    )
), incoming AS MATERIALIZED (
    SELECT coalesce(array_agg(proof), '{}') AS proofs FROM distinct_pairs
), allowed AS MATERIALIZED (
    SELECT distinct_pairs.* FROM distinct_pairs CROSS JOIN incoming
    WHERE NOT read_model.documentary_exclusion_applies((proof).canonical_id, (proof).alias_id, incoming.proofs)
)
SELECT candidate.proof AS evidence, candidate.competition_scope,
       candidate.planned_position_observation_id, candidate.planned_organization_observation_id,
       candidate.legal_organization_observation_id, candidate.branch_relationship_observation_id
FROM allowed AS candidate
WHERE (candidate.proof).cabinet_decision_observation_id IS NULL
   OR candidate.publisher_is_canonical
   OR EXISTS (
       SELECT FROM allowed AS companion
       WHERE ((companion.proof).canonical_id, (companion.proof).cabinet_decision_observation_id,
              (companion.proof).registry_position_observation_id) =
             ((candidate.proof).canonical_id, (candidate.proof).cabinet_decision_observation_id, (candidate.proof).registry_position_observation_id)
         AND (companion.proof).alias_id <> (candidate.proof).alias_id
         AND (candidate.planned_position_observation_id IS NULL OR (
             companion.attested_employment OR (
                 companion.planned_position_observation_id = candidate.planned_position_observation_id AND
                 companion.branch_relationship_observation_id IS NOT DISTINCT FROM candidate.branch_relationship_observation_id AND
                 ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
                 ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
             )
         ))
   );
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_documented_candidates_from_reports(reports knowledge.lobbying_report_witness[])
RETURNS TABLE (
    evidence knowledge.lobbying_documented_identity_link,
    competition_scope text,
    planned_position_observation_id bigint,
    planned_organization_observation_id bigint,
    legal_organization_observation_id bigint,
    branch_relationship_observation_id bigint
)
LANGUAGE sql STABLE AS $$
SELECT *
FROM knowledge.arbitrate_lobbying_documentary_candidates(ARRAY(
    SELECT documentary_input
    FROM knowledge.lobbying_documentary_inputs($1) AS documentary_input
));
$$;
