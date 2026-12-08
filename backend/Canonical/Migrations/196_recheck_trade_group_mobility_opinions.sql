WITH priority AS MATERIALIZED (
    SELECT request_key FROM knowledge.mobility_opinion_career_priorities() WHERE bonus IN (10, 15)
)
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM priority
JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('hatvp-mobility-opinions', priority.request_key)
JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
    (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS edition ON edition.id = checked.document_id
WHERE (request.kind, request.request_key) = (scope.source, scope.scope)
  AND request.outcome = 'documented' AND request.lease_token IS NULL
  AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp())
  AND split_part(edition.version, ':', 2) IN ('23', '24', '25', '26')
  AND EXISTS (
      SELECT FROM ingestion.position_observation AS office
      CROSS JOIN LATERAL ingestion.public_observation_by_id(office.observation_id) AS active
      WHERE office.batch_id = checked.id AND office.position_kind = 'ministerial_cabinet'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.position_observation AS affiliation
      WHERE affiliation.batch_id = checked.id AND affiliation.position_kind = 'professional_affiliation'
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
