-- Re-read prior mobility evidence when a published cabinet role still lacks a proposed affiliation.
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM ingestion.source_scope AS scope
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS edition ON edition.id = checked.document_id
WHERE (scope.source, scope.scope) = (request.kind, request.request_key)
  AND request.kind = 'hatvp-mobility-opinions' AND request.outcome = 'documented'
  AND request.lease_token IS NULL AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND edition.version ~ '^rules:[1-7]:'
  AND EXISTS (
      SELECT FROM ingestion.position_observation AS former
      JOIN ingestion.public_observation_by_id(former.observation_id) AS proof ON true
      WHERE former.batch_id = checked.id AND former.position_kind = 'ministerial_cabinet' AND former.temporal_status = 'ended'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.position_observation AS proposed
      WHERE proposed.batch_id = checked.id AND proposed.temporal_status = 'planned'
  )
  AND EXISTS (
      SELECT FROM ingestion.batch AS catalogue
      JOIN ingestion.observation AS entry ON (entry.batch_id, entry.external_id) = (catalogue.id, scope.scope)
      JOIN ingestion.public_observation_by_id(entry.id) AS proof ON true
      JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
      WHERE catalogue.source = 'ethics' AND read_model.source_edition_is_current(catalogue.source, catalogue.revision)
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
