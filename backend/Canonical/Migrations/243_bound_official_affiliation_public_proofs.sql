-- The public link has already selected its two observation IDs. Check each
-- observation and its dependencies directly before comparing the documents.
CREATE FUNCTION knowledge.official_public_affiliation_by_id(requested_observation bigint)
RETURNS SETOF knowledge.official_affiliation_matching_input
LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    WITH selected AS MATERIALIZED (
        SELECT input.* FROM knowledge.official_affiliation_matching_input AS input
        WHERE input.observation_id = requested_observation
    )
    SELECT selected.* FROM selected
    WHERE read_model.career_edition_is_current(selected.source, selected.revision)
      AND EXISTS (SELECT FROM ingestion.public_observation_by_id(selected.observation_id))
      AND EXISTS (SELECT FROM ingestion.public_observation_by_id(selected.person_observation_id))
      AND EXISTS (SELECT FROM ingestion.public_observation_by_id(selected.organization_observation_id))
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_document AS linked
          JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
          WHERE linked.observation_id IN (selected.observation_id, selected.person_observation_id, selected.organization_observation_id)
      );
$$;

CREATE OR REPLACE VIEW read_model.official_position_affiliation_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id, NULL::text AS reference_id,
       candidate.rule_version, candidate.method, candidate.claim_observation_id AS canonical_observation_id,
       candidate.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS candidate
WHERE candidate.method = 'official_position_affiliation' AND candidate.rule_version = 1 AND candidate.state = 'confirmed'
  AND EXISTS (
      SELECT FROM knowledge.official_public_affiliation_by_id(candidate.claim_observation_id) AS reference
      CROSS JOIN knowledge.official_public_affiliation_by_id(candidate.decision_observation_id) AS mention
      WHERE (reference.person_id, reference.affiliation_identity_role) = (candidate.claimant_id, 'reference')
        AND (mention.person_id, mention.affiliation_identity_role, mention.competition_scope) =
            (candidate.subject_id, 'mention', candidate.competition_scope)
        AND (reference.name_key, reference.institution_key, reference.normalized_title, reference.elected_mandate) =
            (mention.name_key, mention.institution_key, mention.normalized_title, mention.elected_mandate)
        AND reference.source <> mention.source AND reference.document_sha256 <> mention.document_sha256
        AND knowledge.official_affiliation_periods_agree(reference.elected_mandate, reference.mandate_start, mention.mandate_start,
            reference.observed_on, mention.observed_on, mention.affiliation_hearing_on)
  );
