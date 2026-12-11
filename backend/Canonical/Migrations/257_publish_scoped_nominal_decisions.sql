CREATE OR REPLACE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator,
       CASE WHEN batch.publication_scope = '' THEN subject.display_name
            ELSE btrim(concat_ws(' ', scoped_subject.given_name, scoped_subject.family_name)) END AS subject_name,
       batch.publication_scope
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN ingestion.batch AS batch ON batch.id = decision.batch_id
    AND (batch.source, batch.revision) = (projected.source, projected.revision)
LEFT JOIN read_model.projected_identity AS subject ON subject.entity_id = projected.subject_id
    AND batch.publication_scope = ''
LEFT JOIN ingestion.person_observation AS scoped_subject
    ON (scoped_subject.batch_id, scoped_subject.source_entity_id) = (decision.batch_id, decision.person_key)
    AND batch.publication_scope <> ''
-- Scoped decisions use the person observed in the same edition as the act.
WHERE CASE WHEN batch.publication_scope = '' THEN subject.entity_id IS NOT NULL ELSE
    read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
    AND EXISTS (SELECT FROM ingestion.public_observation_by_id(decision.observation_id))
    AND EXISTS (
        SELECT FROM knowledge.identity_evidence AS binding
        JOIN ingestion.public_observation_by_id(scoped_subject.observation_id) AS proof
            ON (proof.id, proof.batch_id) = (binding.observation_id, decision.batch_id)
        WHERE (binding.observation_id, binding.entity_id) = (scoped_subject.observation_id, projected.subject_id)
    )
END AND NOT EXISTS (
    SELECT FROM ingestion.document AS edition
    WHERE projected.source = 'jorf' AND edition.id = projected.document_id
      AND ingestion.jorf_stock_observation_is_withdrawn(edition.version, edition.sha256, decision.published_on)
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal
    WHERE withdrawal.id IN (projected.document_id, subject.document_id)
) AND NOT EXISTS (
    SELECT FROM (VALUES
        (projected.source, 'document', projected.text_id),
        (projected.source, 'document', projected.article_id),
        (projected.source, 'observation', projected.external_id),
        (projected.source, 'observation', projected.source_record_id),
        (subject.source, 'observation', subject.external_id),
        (subject.source, 'observation', subject.source_record_id)
    ) AS key(source, scope, external_id)
    JOIN ingestion.withdrawal AS withdrawal USING (source, scope, external_id)
);

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.batch AS batch
    WHERE (batch.source, batch.revision) = (projected.source, projected.revision) AND batch.publication_scope <> ''
      AND NOT (read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
               AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = projected.observation_id))
) AND (projected.source NOT IN ('jorf', 'hatvp-mobility-opinions') OR EXISTS (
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
    JOIN ingestion.batch AS decision_batch ON (decision_batch.source, decision_batch.revision) = (decision.source, decision.revision)
    JOIN ingestion.batch AS origin ON (origin.source, origin.revision) = (projected.source, projected.revision)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
      AND (decision.revision = projected.revision OR (origin.publication_scope = '' AND decision_batch.publication_scope = ''))
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);
