CREATE OR REPLACE VIEW ingestion.observation_visible_at_source AS
SELECT observation.*, batch.source AS batch_source, batch.publication_scope, batch.revision, batch.document_id
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE observation.visibility = 'public'
  AND CASE WHEN batch.source = 'jorf' AND EXISTS (SELECT FROM ingestion.jorf_removed_nominal_object) THEN NOT EXISTS (
    SELECT FROM (
        SELECT detail.text_id, detail.article_id, detail.published_on
        FROM ingestion.nominal_decision_observation AS detail
        WHERE detail.observation_id = observation.id
        UNION ALL
        SELECT detail.text_id, detail.article_id, detail.published_on
        FROM ingestion.person_observation AS person
        JOIN ingestion.nominal_decision_observation AS detail
          ON (detail.batch_id, detail.person_key) = (person.batch_id, person.source_entity_id)
        WHERE person.observation_id = observation.id
    ) AS act
    WHERE ingestion.jorf_nominal_proof_is_removed(
        act.text_id, ARRAY[act.article_id], coalesce(batch.edition_order, act.published_on::timestamp))
  ) ELSE true END
  AND CASE WHEN batch.source = 'jorf' AND EXISTS (
      SELECT FROM ingestion.withdrawal WHERE source = 'jorf' AND scope = 'document'
  ) THEN NOT EXISTS (
    SELECT FROM ingestion.document AS edition
    WHERE edition.id = batch.document_id
      AND ingestion.jorf_stock_observation_is_withdrawn(edition.version, edition.sha256, observation.observed_on)
  ) ELSE true END
  AND batch.document_id NOT IN (SELECT id FROM ingestion.withdrawn_document)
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

-- Single-identity reads and bulk statistics share the edition and withdrawal
-- checks. Both also require visibility of the observation when indicated here.
CREATE VIEW read_model.identity_document_candidate AS
WITH withdrawn_documents AS MATERIALIZED (
    SELECT id FROM ingestion.withdrawn_document
), withdrawn_nominal_records AS MATERIALIZED (
    SELECT decision.source, decision.source_record_id, decision.revision, decision_batch.publication_scope
    FROM ingestion.withdrawal AS withdrawal
    JOIN read_model.projected_nominal_decision AS decision
        ON withdrawal.source = decision.source AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    JOIN ingestion.batch AS decision_batch
        ON (decision_batch.source, decision_batch.revision) = (decision.source, decision.revision)
    WHERE withdrawal.scope = 'document'
)
SELECT projected.entity_id, projected.kind, projected.display_name, projected.normalized_name, projected.observation_id,
       projected.source, projected.source_entity_id, projected.revision, projected.document_id, projected.source_record_id,
       CASE WHEN projected.source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state,
       (coalesce(origin_batch.publication_scope, '') <> '' OR projected.source IN ('jorf', 'hatvp-mobility-opinions'))
           AS needs_public_observation
FROM read_model.projected_identity AS projected
LEFT JOIN ingestion.batch AS origin_batch
    ON (origin_batch.source, origin_batch.revision) = (projected.source, projected.revision)
WHERE CASE WHEN origin_batch.publication_scope <> '' THEN
    read_model.graph_scope_is_current(origin_batch.source, origin_batch.publication_scope, origin_batch.revision)
    ELSE true END
AND NOT EXISTS (
    SELECT FROM withdrawn_documents AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM withdrawn_nominal_records AS decision
    WHERE origin_batch.id IS NOT NULL AND decision.source = projected.source
      AND decision.source_record_id = projected.source_record_id
      AND (decision.revision = projected.revision
           OR (origin_batch.publication_scope = '' AND decision.publication_scope = ''))
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id, identity_state
FROM read_model.identity_document_candidate AS entry
WHERE NOT entry.needs_public_observation
   OR EXISTS (SELECT FROM ingestion.public_observation_by_id(entry.observation_id));

-- A nominal link checks its two identified entities without building the
-- public identity set for every pair read through the proof adapter.
CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, NULLIF(candidate.reference_id, '') AS reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.method = 'nominal_document' AND candidate.state = 'confirmed' AND candidate.rule_version = 2
AND (assignment.source <> 'dila' OR read_model.career_edition_is_current(assignment.source, assignment.revision))
AND read_model.position_source_proofs_are_public(assignment, detail.position_kind) AND EXISTS (
    SELECT FROM read_model.nominal_decision AS decision
    WHERE decision.observation_id = candidate.decision_observation_id AND decision.subject_id = candidate.subject_id
      AND (candidate.reference_id <> '' OR (
          decision.decision_kind = 'nomination'
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
          AND EXISTS (
              SELECT FROM knowledge.dated_appointment_claim AS claim
              WHERE claim.observation_id = assignment.observation_id AND claim.claimant_id = claimant.entity_id
                AND claim.source = assignment.source AND claim.source <> decision.source
                AND claim.normalized_name = names.normalized_name AND claim.normalized_name = decision.normalized_name
                AND (decision.effective_on = claim.starts_on OR (
                    decision.effective_on IS NULL AND decision.signed_on = claim.starts_on
                    AND EXISTS (
                        SELECT FROM read_model.dated_appointment_signature AS signature
                        WHERE signature.observation_id = decision.observation_id
                    )
                ))
          )
      ))
) AND EXISTS (
    SELECT FROM ingestion.public_observation AS proof WHERE proof.id = assignment.observation_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = claimant.entity_id OFFSET 0
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = organization.entity_id OFFSET 0
);
