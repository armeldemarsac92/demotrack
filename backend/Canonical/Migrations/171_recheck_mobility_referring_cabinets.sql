-- Revisit prior opinions lacking a dated cabinet role when the catalogue name,
-- a signed appointment and the current lobbying registry make a replay relevant.
WITH priority AS MATERIALIZED (
    SELECT request_key FROM knowledge.mobility_opinion_career_priorities() WHERE bonus = 15
)
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM priority
JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('hatvp-mobility-opinions', priority.request_key)
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS edition ON edition.id = checked.document_id
JOIN ingestion.source AS catalogue_source ON catalogue_source.key = 'ethics'
JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
    (catalogue_source.key, catalogue_source.revision, '')
JOIN ingestion.observation AS reference ON (reference.batch_id, reference.external_id, reference.kind) =
    (catalogue.id, scope.scope, 'ethics_opinion')
JOIN ingestion.public_observation_by_id(reference.id) AS active_reference ON true
WHERE (request.kind, request.request_key) = (scope.source, scope.scope)
  AND request.outcome IN ('no-documentary-claim', 'documented') AND request.lease_token IS NULL
  AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND edition.version ~ '^rules:([1-9]|1[0-8]):'
  AND NOT EXISTS (
      SELECT FROM ingestion.position_observation AS office
      WHERE office.batch_id = checked.id AND office.position_kind = 'ministerial_cabinet'
        AND office.effective_from_precision = 'day' AND office.effective_to_precision = 'day'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawn
      WHERE withdrawn.source = scope.source AND (
          (withdrawn.scope = 'document' AND withdrawn.external_id = ANY (
              ingestion.document_withdrawal_keys(scope.source, edition.external_id, edition.version, edition.sha256)
              || ARRAY[edition.url, scope.scope]
          )) OR (withdrawn.scope = 'observation' AND withdrawn.external_id = scope.scope)
      )
  );
