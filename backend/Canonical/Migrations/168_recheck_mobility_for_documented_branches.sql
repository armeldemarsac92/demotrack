-- Revisit prior verified readings of contemplated association directorships.
-- The new reader can retrieve an independently stated organizational relation.
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM ingestion.source_scope AS scope
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS edition ON edition.id = checked.document_id
JOIN ingestion.source AS catalogue_source ON catalogue_source.key = 'ethics'
JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
    (catalogue_source.key, catalogue_source.revision, '')
JOIN ingestion.observation AS reference ON (reference.batch_id, reference.external_id, reference.kind) =
    (catalogue.id, scope.scope, 'ethics_opinion')
JOIN ingestion.public_observation_by_id(reference.id) AS active_reference ON true
WHERE scope.source = 'hatvp-mobility-opinions' AND (request.kind, request.request_key) = (scope.source, scope.scope)
  AND request.outcome IN ('no-documentary-claim', 'documented') AND request.lease_token IS NULL
  AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND edition.version ~ '^rules:([1-9]|1[0-7]):'
  AND EXISTS (
      SELECT FROM ingestion.position_observation AS role
      JOIN ingestion.organization_observation AS host ON (host.batch_id, host.source_entity_id) =
          (role.batch_id, role.organization_key)
      WHERE role.batch_id = checked.id AND role.position_kind = 'professional_affiliation'
        AND role.temporal_status = 'planned' AND role.normalized_title ~ '^direct(eur|rice) general(e)? .+'
        AND host.original_type = 'association'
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
