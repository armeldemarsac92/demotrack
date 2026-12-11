-- Re-read opinions with a public cabinet role where the former parser left no proposed role.
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM ingestion.source_scope AS scope
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS edition ON edition.id = checked.document_id
WHERE (scope.source, scope.scope) = (request.kind, request.request_key)
  AND request.kind = 'hatvp-mobility-opinions' AND request.outcome = 'documented'
  AND request.lease_token IS NULL AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND edition.version LIKE 'rules:6:%'
  AND EXISTS (
      SELECT FROM ingestion.position_observation AS former
      WHERE former.batch_id = checked.id AND former.position_kind = 'ministerial_cabinet'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.position_observation AS proposed
      WHERE proposed.batch_id = checked.id AND proposed.temporal_status = 'planned'
  )
  AND EXISTS (
      SELECT FROM ingestion.public_observation AS entry
      JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = entry.id
      JOIN ingestion.batch AS catalogue ON catalogue.id = entry.batch_id
      WHERE catalogue.source = 'ethics' AND entry.external_id = scope.scope
        AND read_model.source_edition_is_current(catalogue.source, catalogue.revision)
        AND opinion.reference_url = edition.url
        AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise')
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawn
      WHERE (withdrawn.source, withdrawn.scope) = (scope.source, 'document')
        AND withdrawn.external_id = ANY (
            ingestion.document_withdrawal_keys(scope.source, edition.external_id, edition.version, edition.sha256)
            || ARRAY[edition.url, scope.scope]
        )
  );
