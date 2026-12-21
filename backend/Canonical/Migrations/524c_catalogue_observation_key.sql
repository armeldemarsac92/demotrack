-- The typed foreign key already establishes the observation kind.
-- Start a catalogue lookup from the exact published key across editions.
CREATE INDEX opinion_observation_key ON ingestion.observation (external_id) INCLUDE (id)
WHERE kind = 'ethics_opinion';

CREATE OR REPLACE VIEW read_model.opinion_record AS
SELECT opinion.observation_id, batch.source, batch.document_id, observed.external_id
FROM ingestion.ethics_opinion_observation opinion
JOIN ingestion.observation observed ON observed.id = opinion.observation_id AND observed.kind = 'ethics_opinion'
JOIN ingestion.batch batch ON batch.id = opinion.batch_id
JOIN knowledge.source_projection current ON current.source = batch.source
WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND (batch.revision = current.revision OR (batch.revision < current.revision
    AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = batch.id)
    AND NOT EXISTS (
        SELECT FROM ingestion.ethics_opinion_observation newer
        JOIN ingestion.batch revision ON revision.id = newer.batch_id
        WHERE (newer.opinion_number, newer.opinion_on) = (opinion.opinion_number, opinion.opinion_on)
          AND revision.source = batch.source AND revision.revision > batch.revision
          AND (revision.revision = current.revision OR revision.revision < current.revision
              AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = revision.id))
    )
    AND NOT EXISTS (
        SELECT FROM ingestion.batch revision
        JOIN ingestion.observation newer ON newer.batch_id = revision.id AND newer.external_id = observed.external_id
        WHERE revision.source = batch.source AND revision.revision > batch.revision
          AND (revision.revision = current.revision OR revision.revision < current.revision
              AND EXISTS (SELECT FROM knowledge.snapshot_publication WHERE batch_id = revision.id))
    )
  ));
