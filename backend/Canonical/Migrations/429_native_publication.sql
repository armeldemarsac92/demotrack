-- Mark previously accepted native editions once. New admissions opt in at capture.
ALTER TABLE ingestion.batch ADD COLUMN native_publication boolean NOT NULL DEFAULT false
    CHECK (NOT native_publication OR publication_scope <> '');

UPDATE ingestion.batch b SET native_publication = true
FROM ingestion.document d
WHERE b.source = 'groupe-sos-news' AND starts_with(b.publication_scope, 'groupe-sos-news:/actualites/')
  AND (d.source, d.id, d.external_id) = (b.source, b.document_id, b.publication_scope)
  AND d.published_on IS NOT NULL
  AND d.url = 'https://www.groupe-sos.org' || substr(b.publication_scope, length(b.source) + 2)
  AND d.version IN ('rules:1:capture:' || b.revision, 'rules:2:capture:' || b.revision)
  AND NOT EXISTS (
      SELECT FROM ingestion.observation o
      WHERE o.batch_id = b.id AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key w
          WHERE (w.observation_id, w.scope, w.external_id) = (o.id, 'document', d.url)
      )
  );

-- Only the accepted edition can be current. public_observation checks
-- withdrawal of each fact, its aliases and both document references.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT source, scope, revision, visible OR (p.scope <> '' AND EXISTS (
            SELECT FROM ingestion.source_scope s
            JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) = (s.source, s.scope, s.revision)
            WHERE (s.source, s.scope, s.revision) = (p.source, p.scope, p.revision)
              AND b.native_publication
        )) AS visible
        FROM (%s) p
    $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass), E'; \n'));
END
$migration$;
