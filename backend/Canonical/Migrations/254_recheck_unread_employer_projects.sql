-- Revisit older mobility opinions with a signed appointment and a registry lead
-- when the reader did not previously capture either an intended or an observed employer.
WITH registry_leads AS MATERIALIZED (
    SELECT request_key FROM knowledge.mobility_opinion_registry_leads()
), unread_projects AS MATERIALIZED (
    SELECT scope.scope
    FROM registry_leads AS lead
    JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('hatvp-mobility-opinions', lead.request_key)
    JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
        (scope.source, scope.scope, scope.revision)
    JOIN ingestion.document AS edition ON edition.id = checked.document_id
    WHERE edition.version ~ '^rules:([1-9]|[12][0-9]|3[0-5])(:|$)'
      AND EXISTS (
          SELECT FROM ingestion.position_observation AS office
          WHERE office.batch_id = checked.id AND office.position_kind = 'ministerial_cabinet'
            AND EXISTS (SELECT FROM read_model.signed_cabinet_appointment_fact_at(office.observation_id))
      )
      AND NOT EXISTS (
          SELECT FROM ingestion.position_observation AS affiliation
          WHERE affiliation.batch_id = checked.id AND affiliation.position_kind = 'professional_affiliation'
            AND affiliation.temporal_status IN ('planned', 'observed_current')
      )
)
UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
FROM unread_projects
WHERE request.kind = 'hatvp-mobility-opinions' AND request.request_key = unread_projects.scope
  AND request.outcome = 'documented' AND request.lease_token IS NULL
  AND (request.next_attempt_at IS NULL OR request.next_attempt_at > statement_timestamp());
