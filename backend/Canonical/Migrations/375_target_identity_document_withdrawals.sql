-- Let point lookups start from the requested identity and its document instead
-- of materializing withdrawals for unrelated identities on every lookup.
CREATE OR REPLACE VIEW read_model.identity_document_candidate AS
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
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    JOIN ingestion.batch AS decision_batch
        ON (decision_batch.source, decision_batch.revision) = (decision.source, decision.revision)
    WHERE origin_batch.id IS NOT NULL AND decision.source = projected.source
      AND decision.source_record_id = projected.source_record_id
      AND (decision.revision = projected.revision
           OR (origin_batch.publication_scope = '' AND decision_batch.publication_scope = ''))
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);
