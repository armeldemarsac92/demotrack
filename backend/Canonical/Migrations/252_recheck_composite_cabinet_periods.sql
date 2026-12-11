-- Re-read published mobility opinions that merged a dated successor into a cabinet title.
WITH composite_scopes AS MATERIALIZED (
    SELECT scope.scope
    FROM ingestion.source_scope AS scope
    JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
        (scope.source, scope.scope, scope.revision)
    JOIN ingestion.document AS edition ON edition.id = checked.document_id
    WHERE scope.source = 'hatvp-mobility-opinions' AND edition.version ~ '^rules:([1-9]|[12][0-9]|3[0-4]):'
      AND EXISTS (
          SELECT FROM ingestion.position_observation AS office
          JOIN LATERAL ingestion.public_observation_by_id(office.observation_id) AS active_office ON true
          WHERE office.batch_id = checked.id AND office.position_kind = 'ministerial_cabinet'
            AND office.title ~* '(^|[^[:alpha:]])puis[[:space:]]*,'
      )
)
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM composite_scopes
WHERE request.kind = 'hatvp-mobility-opinions' AND request.request_key = composite_scopes.scope
  AND request.outcome = 'documented' AND request.lease_token IS NULL
  AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp());
