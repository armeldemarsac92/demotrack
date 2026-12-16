-- Keep the catalogue check independent of the last full stock confirmation.
ALTER TABLE ingestion.source ADD COLUMN catalogue_checked_at timestamptz;

-- V already recorded notices here, including missing archives.
CREATE TABLE IF NOT EXISTS ingestion.collection_jorf_daily_issue (
    archive text PRIMARY KEY CHECK (archive <> ''),
    edition_order timestamp without time zone NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('announced', 'invalid-edition', 'archive-unavailable', 'withdrawn', 'covered-by-stock')),
    last_checked_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    last_checked_mapping_revision integer CHECK (last_checked_mapping_revision > 0)
);

-- A daily archive may carry removals outside a newer stock's window. Only
-- close a notice when the archive itself has been checked or withdrawn.
CREATE FUNCTION ingestion.pending_jorf_daily_issues(reader integer)
RETURNS TABLE (archive text, edition_order timestamp, outcome text, last_checked_at timestamptz, first_check boolean)
LANGUAGE sql STABLE AS $$
    SELECT issue.archive, issue.edition_order, issue.outcome, issue.last_checked_at,
           coalesce(issue.last_checked_mapping_revision, 0) < reader
    FROM ingestion.collection_jorf_daily_issue issue
    WHERE issue.outcome NOT IN ('withdrawn', 'covered-by-stock')
      AND issue.archive = 'JORF_' || to_char(issue.edition_order, 'YYYYMMDD-HH24MISS') || '.tar.gz'
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal w
          WHERE w.source = 'jorf' AND w.scope = 'document'
            AND w.external_id IN (issue.archive, 'https://echanges.dila.gouv.fr/OPENDATA/JORF/' || issue.archive))
      AND NOT EXISTS (
          SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
          WHERE b.source = 'jorf' AND b.edition_order = issue.edition_order AND d.external_id = issue.archive
            AND (substring(d.version FROM '^rules:([0-9]{1,9}):daily$')::integer >= reader
                 OR EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)));
$$;
