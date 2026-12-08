CREATE FUNCTION knowledge.official_affiliation_dates_concordant(reference_on date, mention_on date, hearing_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT (hearing_on IS NULL OR hearing_on <= mention_on)
        AND abs(reference_on - coalesce(hearing_on, mention_on)) <= 31;
$$;

CREATE OR REPLACE FUNCTION knowledge.official_position_affiliation_candidates(
    scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH mentions AS MATERIALIZED (
        SELECT input.*, role.affiliation_hearing_on
        FROM knowledge.official_public_position_input AS input
        JOIN ingestion.position_observation AS role ON role.observation_id = input.observation_id
        WHERE input.affiliation_identity_role = 'mention'
          AND (scope_key IS NULL OR input.publication_scope = scope_key)
          AND (aliases IS NULL OR input.person_id = ANY(aliases))
    ), reference_positions AS MATERIALIZED (
        SELECT * FROM knowledge.official_public_position_input WHERE affiliation_identity_role = 'reference'
          AND (claimants IS NULL OR person_id = ANY(claimants))
    ), matching AS MATERIALIZED (
        SELECT reference.person_id AS claimant_id, mention.person_id AS subject_id,
               reference.observation_id AS claim_observation_id, mention.observation_id AS decision_observation_id,
               mention.competition_scope
        FROM mentions AS mention
        JOIN reference_positions AS reference ON
            (reference.person_name, reference.organization_name, reference.normalized_title) =
                (mention.person_name, mention.organization_name, mention.normalized_title)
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
    ) AS mention_proof;
$$;

CREATE OR REPLACE VIEW read_model.official_position_affiliation_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id, NULL::text AS reference_id,
       candidate.rule_version, candidate.method, candidate.claim_observation_id AS canonical_observation_id,
       candidate.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS candidate
WHERE candidate.method = 'official_position_affiliation' AND candidate.rule_version = 1 AND candidate.state = 'confirmed'
  AND EXISTS (
      SELECT FROM knowledge.official_public_position_proof AS reference
      JOIN knowledge.official_public_position_proof AS mention ON mention.source <> reference.source
          AND mention.document_sha256 <> reference.document_sha256
      JOIN ingestion.position_observation AS role ON role.observation_id = mention.observation_id
      WHERE (reference.observation_id, reference.person_id, reference.affiliation_identity_role) =
            (candidate.claim_observation_id, candidate.claimant_id, 'reference')
        AND (mention.observation_id, mention.person_id, mention.affiliation_identity_role, mention.competition_scope) =
            (candidate.decision_observation_id, candidate.subject_id, 'mention', candidate.competition_scope)
        AND knowledge.official_affiliation_dates_concordant(reference.observed_on, mention.observed_on, role.affiliation_hearing_on)
  );

-- Re-evaluate the affected identities through the resolver on the next projection.
CREATE TABLE knowledge.official_affiliation_recheck (
    claimant_id uuid PRIMARY KEY REFERENCES knowledge.identity(id)
);

WITH dated AS MATERIALIZED (
    SELECT array_agg(DISTINCT proof.person_id) AS aliases
    FROM knowledge.official_public_position_input AS proof
    JOIN ingestion.position_observation AS role ON role.observation_id = proof.observation_id
    WHERE role.affiliation_hearing_on IS NOT NULL
    HAVING count(*) > 0
)
INSERT INTO knowledge.official_affiliation_recheck (claimant_id)
SELECT claimant_id FROM dated
CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(NULL, NULL, dated.aliases) AS candidate
UNION
SELECT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
JOIN ingestion.position_observation AS role ON role.observation_id = candidate.decision_observation_id
WHERE (candidate.method, candidate.rule_version) = ('official_position_affiliation', 1)
  AND candidate.state <> 'superseded' AND role.affiliation_hearing_on IS NOT NULL;
