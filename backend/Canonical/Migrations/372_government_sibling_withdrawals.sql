CREATE OR REPLACE VIEW read_model.government_nominal_decision_proof AS
SELECT decision.observation_id, decision.subject_id, decision.normalized_name, decision.text_id,
       decision.article_id, decision.document_id, decision.document_key, decision.source_record_id,
       decision.external_id, decision.source, decision.revision, decision.decision_kind, decision.title,
       decision.excerpt, decision.published_on, decision.signed_on, decision.effective_on,
       decision.context_locator, decision.context_excerpt, decision.locator, decision.subject_name,
       detail.government_act_silent
FROM read_model.nominal_decision AS decision
JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
WHERE decision.source = 'jorf' AND decision.decision_kind = 'nomination'
  AND (decision.effective_on IS NOT NULL OR NOT detail.government_act_silent OR (
      NOT ingestion.jorf_nominal_proof_is_removed(
          detail.text_id, detail.government_act_article_ids, coalesce(batch.edition_order, detail.published_on::timestamp))
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawal
          WHERE withdrawal.source = decision.source AND withdrawal.scope = 'document'
            AND withdrawal.external_id = ANY(detail.government_act_article_ids)
      )
  ))
  -- A newer scoped edition can revise another operative article of the same decree.
  AND NOT EXISTS (
    SELECT FROM knowledge.nominal_article_revision AS replacement
    JOIN ingestion.batch AS replacement_batch ON replacement_batch.id = replacement.batch_id
    WHERE replacement.source = 'jorf' AND replacement.text_id = decision.text_id
      AND (replacement.edition_order, replacement_batch.revision) > (batch.edition_order, batch.revision)
  );
