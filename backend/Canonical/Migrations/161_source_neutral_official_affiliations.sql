ALTER TABLE ingestion.position_observation
    ADD COLUMN affiliation_identity_role text CHECK (
        affiliation_identity_role IS NULL OR (
            (affiliation_identity_role = 'reference' AND temporal_status = 'observed_current'
                OR affiliation_identity_role = 'mention' AND temporal_status IN ('unknown', 'observed_current'))
            AND organization_key IS NOT NULL AND NOT temporal_conflict
        )
    );

-- Translate editions ingested before the mappers supplied an affiliation role.
UPDATE ingestion.position_observation AS position
SET affiliation_identity_role = 'reference'
FROM ingestion.batch AS batch, ingestion.organization_observation AS organization
WHERE batch.id = position.batch_id AND (organization.batch_id, organization.source_entity_id) =
      (batch.id, position.organization_key)
  AND batch.source = 'dila' AND batch.publication_scope = ''
  AND position.position_kind = 'administrative_assignment' AND position.temporal_status = 'observed_current'
  AND organization.organization_kind = 'administrative_service' AND organization.sector = 'public'
  AND NOT position.temporal_conflict;

UPDATE ingestion.position_observation AS position
SET affiliation_identity_role = 'mention'
FROM ingestion.batch AS batch
WHERE batch.id = position.batch_id AND batch.source = 'assemblee-hearings' AND batch.publication_scope <> ''
  AND position.position_kind IN ('professional_affiliation', 'institutional_relations')
  AND position.temporal_status = 'unknown' AND position.organization_key IS NOT NULL AND NOT position.temporal_conflict;

-- A document's scope is unique within its source. Preserve existing decisions and their history.
UPDATE knowledge.identity_candidate AS decision
SET competition_scope = jsonb_build_array(batch.source, batch.publication_scope)::text
FROM ingestion.position_observation AS position
JOIN ingestion.batch AS batch ON batch.id = position.batch_id
WHERE decision.method = 'official_position_affiliation' AND decision.decision_observation_id = position.observation_id;

CREATE OR REPLACE VIEW knowledge.official_public_position_input AS
SELECT position.observation_id, position.person_id, position.source, position.revision, batch.publication_scope,
       person.normalized_name AS person_name, organization.normalized_name AS organization_name,
       detail.normalized_title, role_observation.observed_on,
       person.observation_id AS person_observation_id, organization.observation_id AS organization_observation_id,
       detail.batch_id, detail.affiliation_identity_role,
       jsonb_build_array(batch.source, batch.publication_scope)::text AS competition_scope, document.sha256 AS document_sha256
FROM read_model.projected_position AS position
JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (batch.id, detail.person_key)
JOIN ingestion.organization_observation AS organization
    ON (organization.batch_id, organization.source_entity_id) = (batch.id, detail.organization_key)
JOIN ingestion.observation AS role_observation ON role_observation.id = position.observation_id
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = detail.observation_id
JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
WHERE detail.affiliation_identity_role IS NOT NULL AND role_observation.assertion_kind = 'official_record'
  AND role_observation.observed_on IS NOT NULL
  AND strpos(person.normalized_name, ' ') > 0 AND organization.normalized_name <> '' AND detail.normalized_title <> ''
  AND (detail.affiliation_identity_role <> 'reference'
       OR person.given_name ~ '[[:alpha:]]{2}' AND person.family_name ~ '[[:alpha:]]{2}');

CREATE OR REPLACE VIEW knowledge.official_public_position_proof AS
SELECT input.* FROM knowledge.official_public_position_input AS input
WHERE read_model.career_edition_is_current(input.source, input.revision)
  AND EXISTS (SELECT FROM ingestion.public_observation AS position WHERE position.id = input.observation_id)
  AND EXISTS (SELECT FROM ingestion.public_observation AS person WHERE person.id = input.person_observation_id)
  AND EXISTS (SELECT FROM ingestion.public_observation AS employer WHERE employer.id = input.organization_observation_id)
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id IN (input.observation_id, input.person_observation_id, input.organization_observation_id)
  );

CREATE OR REPLACE FUNCTION knowledge.official_position_affiliation_candidates(
    scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH mentions AS MATERIALIZED (
        SELECT * FROM knowledge.official_public_position_input WHERE affiliation_identity_role = 'mention'
          AND (scope_key IS NULL OR publication_scope = scope_key)
          AND (aliases IS NULL OR person_id = ANY(aliases))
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
          AND abs(reference.observed_on - mention.observed_on) <= 31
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
      WHERE (reference.observation_id, reference.person_id, reference.affiliation_identity_role) =
            (candidate.claim_observation_id, candidate.claimant_id, 'reference')
        AND (mention.observation_id, mention.person_id, mention.affiliation_identity_role, mention.competition_scope) =
            (candidate.decision_observation_id, candidate.subject_id, 'mention', candidate.competition_scope)
  );
