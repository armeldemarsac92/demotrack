CREATE INDEX ethics_opinion_batch_idx ON ingestion.ethics_opinion_observation (batch_id);

CREATE VIEW ingestion.observation_visible_at_source AS
SELECT observation.*, batch.source AS batch_source, batch.publication_scope, batch.revision, batch.document_id
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.visibility = 'public'
  AND NOT EXISTS (
    SELECT FROM ingestion.document AS edition
    WHERE batch.source = 'jorf' AND edition.id = batch.document_id
      AND ingestion.jorf_stock_observation_is_withdrawn(edition.version, edition.sha256, observation.observed_on)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = batch.document_id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (observation.external_id, observation.source_record_id)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = observation.id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_exclusion_group AS exclusion
    JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
        AND withdrawn.group_key = exclusion.group_key
    WHERE exclusion.observation_id = observation.id
      AND NOT (coalesce(exclusion.member_key, observation.external_id) = ANY (withdrawn.retained_keys))
  );

CREATE FUNCTION ingestion.mobility_opinion_scope_is_public(
    scope_key text, edition_id bigint, batch_revision bigint, opinion_date date)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.source_scope AS scope
        JOIN ingestion.document AS notice ON notice.id = edition_id
        JOIN ingestion.source AS catalogue ON catalogue.key = 'ethics'
        JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
            (catalogue.key, catalogue.revision)
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projected.source, projected.revision)
        JOIN ingestion.observation_visible_at_source AS entry
            ON (entry.batch_id, entry.external_id) = (batch.id, scope_key)
        JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = entry.id
        WHERE (scope.source, scope.scope, scope.revision) = ('hatvp-mobility-opinions', scope_key, batch_revision)
          AND opinion.opinion_on = opinion_date AND opinion.reference_url = notice.url
          AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
                                   'Création / reprise d''entreprise')
    );
$$;

CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT id, batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references
FROM ingestion.observation_visible_at_source AS observation
WHERE CASE WHEN observation.batch_source = 'hatvp-mobility-opinions'
           THEN ingestion.mobility_opinion_scope_is_public(
               observation.publication_scope, observation.document_id, observation.revision, observation.observed_on)
           ELSE true END;

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE (projected.source NOT IN ('jorf', 'hatvp-mobility-opinions') OR EXISTS (
    SELECT FROM ingestion.public_observation AS evidence WHERE evidence.id = projected.observation_id
)) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);

CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, candidate.reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.state = 'confirmed' AND candidate.rule_version = 2 AND EXISTS (
    SELECT FROM read_model.nominal_decision AS decision
    WHERE decision.observation_id = candidate.decision_observation_id AND decision.subject_id = candidate.subject_id
) AND EXISTS (
    SELECT FROM ingestion.public_observation AS proof WHERE proof.id = assignment.observation_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = claimant.entity_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = organization.entity_id
);

CREATE OR REPLACE FUNCTION read_model.position_source_proofs_are_public(entry read_model.projected_position, kind text)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF entry.employer_person_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM read_model.identity WHERE entity_id = entry.employer_person_id
    ) THEN
        RETURN false;
    END IF;
    IF entry.employer_position_observation_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM ingestion.public_observation WHERE id = entry.employer_position_observation_id
    ) THEN
        RETURN false;
    END IF;
    IF kind = 'parliamentary_collaboration' AND entry.source = 'assemblee' THEN
        RETURN EXISTS (
            SELECT FROM ingestion.public_parliamentary_collaboration WHERE observation_id = entry.observation_id
        );
    END IF;
    RETURN true;
END;
$$;

INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
SELECT 'hatvp-mobility-opinions', proof.external_id, proof.document_id, 10
FROM read_model.prevention_proof AS proof
JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
WHERE proof.source = 'ethics' AND opinion.category IN (
    'Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise')
ON CONFLICT DO NOTHING;
