-- The new reader can attribute a dated regional administrative role to the
-- applicant. Empty checks from the preceding mapping contain no role to match.
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM ingestion.source_scope AS scope
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision) AND checked.received = 0
JOIN ingestion.document AS edition ON edition.id = checked.document_id
JOIN ingestion.source AS active ON active.key = 'ethics'
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
    (active.key, active.revision, '')
JOIN ingestion.observation AS reference ON (reference.batch_id, reference.external_id, reference.kind) =
    (catalogue.id, scope.scope, 'ethics_opinion')
JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = reference.id
JOIN ingestion.public_observation_by_id(reference.id) AS active_reference ON true
WHERE (request.kind, request.request_key) = (scope.source, scope.scope)
  AND request.kind = 'hatvp-mobility-opinions' AND request.outcome = 'no-documentary-claim'
  AND request.lease_token IS NULL AND request.next_attempt_at > statement_timestamp()
  AND opinion.category = 'Reconversion professionnelle (agent)' AND edition.version LIKE 'rules:36:%'
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawn
      WHERE withdrawn.source = scope.source AND (
          (withdrawn.scope = 'document' AND withdrawn.external_id = ANY (
              ingestion.document_withdrawal_keys(scope.source, edition.external_id, edition.version, edition.sha256)
              || ARRAY[edition.url, scope.scope]
          )) OR (withdrawn.scope = 'observation' AND withdrawn.external_id = scope.scope)
      )
  );
