-- Follow-ups belong to an edition, including the last pending attempt of
-- a restored edition. Independent publication streams must not overwrite it.
ALTER TABLE knowledge.registry_followup ADD COLUMN source text REFERENCES ingestion.source(key);
UPDATE knowledge.registry_followup job SET source = event.source
FROM events.event_journal event WHERE job.event_id = event.event_id;
ALTER TABLE knowledge.registry_followup
    ALTER COLUMN source SET NOT NULL,
    DROP CONSTRAINT registry_followup_pkey,
    ADD PRIMARY KEY (kind, source);

CREATE INDEX interest_register_by_edition ON ingestion.organization_observation(batch_id)
    WHERE organization_kind = 'registered_interest_organization';

CREATE OR REPLACE VIEW knowledge.current_registry_event AS
SELECT event.event_id, event.import_id, event.revision, event.source
FROM events.event_journal AS event
JOIN knowledge.source_projection AS published USING (source, revision)
JOIN ingestion.batch AS batch ON batch.id = event.import_id
WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = event.source
                  AND newer.publication_scope = '' AND newer.revision > event.revision)
  -- An empty successor must still settle the work of the preceding register.
  AND EXISTS (
      SELECT FROM ingestion.batch edition
      JOIN ingestion.organization_observation entry ON entry.batch_id = edition.id
      WHERE edition.source = batch.source AND edition.publication_scope = ''
        AND edition.publication_mode = 'snapshot' AND edition.revision <= batch.revision
        AND entry.organization_kind = 'registered_interest_organization'
  );

DROP FUNCTION IF EXISTS knowledge.lobbying_roster_names_for_sirens(text[]);
DROP FUNCTION IF EXISTS knowledge.refresh_lobbying_client_relations(text);
