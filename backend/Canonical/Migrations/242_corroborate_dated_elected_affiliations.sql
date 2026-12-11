ALTER TABLE ingestion.person_observation
    ADD COLUMN normalized_name_parts text[] CHECK (cardinality(normalized_name_parts) = 2);

CREATE VIEW knowledge.official_affiliation_matching_input AS
SELECT input.*, role.affiliation_hearing_on, role.position_kind = 'elected_mandate' AS elected_mandate,
       CASE WHEN role.effective_from_precision = 'day' THEN role.effective_from END AS mandate_start,
       CASE WHEN role.position_kind = 'elected_mandate' THEN authority.identifier ELSE input.organization_name END AS institution_key,
       CASE WHEN role.position_kind <> 'elected_mandate' THEN ARRAY[input.person_name]
            WHEN person.normalized_name_parts[1] <> '' AND person.normalized_name_parts[2] <> '' THEN person.normalized_name_parts
       END AS name_key
FROM knowledge.official_public_position_input AS input
JOIN ingestion.position_observation AS role ON role.observation_id = input.observation_id
JOIN ingestion.person_observation AS person ON person.observation_id = input.person_observation_id
JOIN ingestion.organization_observation AS organization ON organization.observation_id = input.organization_observation_id
LEFT JOIN LATERAL (
    SELECT min(identifier) AS identifier
    FROM unnest(organization.registry_identifiers) AS key(identifier)
    WHERE organization.organization_kind = 'regional_council' AND identifier ~ '^insee:region:[0-9]{2}$'
    HAVING count(DISTINCT identifier) = 1
) AS authority ON role.position_kind = 'elected_mandate';

CREATE FUNCTION knowledge.official_affiliation_periods_agree(
    elected_mandate boolean, reference_start date, mention_start date, reference_on date, mention_on date, hearing_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE WHEN elected_mandate THEN reference_start = mention_start
                ELSE knowledge.official_affiliation_dates_concordant(reference_on, mention_on, hearing_on) END;
$$;

CREATE OR REPLACE FUNCTION knowledge.official_position_affiliation_candidates(
    scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH mentions AS MATERIALIZED (
        SELECT * FROM knowledge.official_affiliation_matching_input
        WHERE affiliation_identity_role = 'mention'
          AND (scope_key IS NULL OR publication_scope = scope_key)
          AND (aliases IS NULL OR person_id = ANY(aliases))
    ), reference_positions AS MATERIALIZED (
        SELECT * FROM knowledge.official_affiliation_matching_input
        WHERE affiliation_identity_role = 'reference'
          AND (claimants IS NULL OR person_id = ANY(claimants))
    ), matching AS MATERIALIZED (
        SELECT reference.person_id AS claimant_id, mention.person_id AS subject_id,
               reference.observation_id AS claim_observation_id, mention.observation_id AS decision_observation_id,
               mention.competition_scope
        FROM mentions AS mention
        JOIN reference_positions AS reference
          ON (reference.name_key, reference.institution_key, reference.normalized_title, reference.elected_mandate) =
             (mention.name_key, mention.institution_key, mention.normalized_title, mention.elected_mandate)
        WHERE reference.source <> mention.source AND reference.person_id <> mention.person_id
          AND reference.document_sha256 <> mention.document_sha256
          AND knowledge.official_affiliation_periods_agree(reference.elected_mandate, reference.mandate_start, mention.mandate_start,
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
      SELECT FROM knowledge.official_affiliation_matching_input AS reference
      JOIN knowledge.official_affiliation_matching_input AS mention
        ON (reference.name_key, reference.institution_key, reference.normalized_title, reference.elected_mandate) =
           (mention.name_key, mention.institution_key, mention.normalized_title, mention.elected_mandate)
       AND reference.source <> mention.source AND reference.document_sha256 <> mention.document_sha256
      WHERE (reference.observation_id, reference.person_id, reference.affiliation_identity_role) =
            (candidate.claim_observation_id, candidate.claimant_id, 'reference')
        AND (mention.observation_id, mention.person_id, mention.affiliation_identity_role, mention.competition_scope) =
            (candidate.decision_observation_id, candidate.subject_id, 'mention', candidate.competition_scope)
        AND knowledge.official_affiliation_periods_agree(reference.elected_mandate, reference.mandate_start, mention.mandate_start,
            reference.observed_on, mention.observed_on, mention.affiliation_hearing_on)
        AND EXISTS (SELECT FROM knowledge.official_public_position_proof AS proof WHERE proof.observation_id = reference.observation_id)
        AND EXISTS (SELECT FROM knowledge.official_public_position_proof AS proof WHERE proof.observation_id = mention.observation_id)
  );
