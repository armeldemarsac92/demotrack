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
  -- The batch document belongs to the same source by foreign key. Keep the
  -- lookup correlated so a single proof does not scan other sources' withdrawals.
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawn
    WHERE (withdrawn.source, withdrawn.id) = (batch.source, batch.document_id)
    OFFSET 0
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
