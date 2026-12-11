ALTER TABLE knowledge.enrichment_request
    ADD COLUMN admission_event_id uuid REFERENCES events.event_journal (event_id);

CREATE FUNCTION knowledge.clear_stale_enrichment_admission() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.admission_event_id := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_stale_enrichment_admission
    BEFORE UPDATE OF input_revision, documentary_generation, priority ON knowledge.enrichment_request
    FOR EACH ROW
    WHEN (OLD.admission_event_id IS NOT NULL AND NEW.admission_event_id = OLD.admission_event_id AND
          (OLD.input_revision, OLD.documentary_generation, OLD.priority) IS DISTINCT FROM
          (NEW.input_revision, NEW.documentary_generation, NEW.priority))
    EXECUTE FUNCTION knowledge.clear_stale_enrichment_admission();

CREATE TABLE ingestion.batch_enrichment_admission (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    admission_event_id uuid NOT NULL REFERENCES events.event_journal (event_id)
);

CREATE VIEW knowledge.enrichment_batch_operator_input AS
WITH RECURSIVE lineage AS (
    SELECT admission.batch_id, introduction.batch_id AS ancestor_batch_id, introduction.execution_origin
    FROM ingestion.batch_enrichment_admission AS admission
    JOIN ingestion.batch_origin AS introduction
        ON introduction.batch_id = admission.batch_id AND introduction.introduced
       AND introduction.execution_origin = 'worker_enrichment'

    UNION ALL

    -- The admission event names the historical parent batch. Its introduction
    -- remains the same after a subsequent source revision or duplicate import.
    SELECT child.batch_id, parent.id, introduction.execution_origin
    FROM lineage AS child
    JOIN ingestion.batch_enrichment_admission AS admission ON admission.batch_id = child.ancestor_batch_id
    JOIN events.event_journal AS event
        ON event.event_id = admission.admission_event_id AND event.event_type = 'observation_batch_accepted'
    JOIN ingestion.batch AS parent
        ON (parent.id, parent.source, parent.revision) = (event.import_id, event.source, event.revision)
    JOIN events.consumer_receipts AS receipt
        ON receipt.event_id = event.event_id AND receipt.consumer_name = 'canonical_identity'
    JOIN ingestion.batch_origin AS introduction ON introduction.batch_id = parent.id AND introduction.introduced
    WHERE child.execution_origin = 'worker_enrichment'
) CYCLE ancestor_batch_id SET is_cycle USING visited_batches
SELECT admission.batch_id, root.execution_origin IN ('manual_import', 'cli_enrichment') AS operator_input
FROM ingestion.batch_enrichment_admission AS admission
LEFT JOIN lineage AS root
    ON root.batch_id = admission.batch_id AND NOT root.is_cycle
   AND root.execution_origin IN ('scheduled_collection', 'manual_import', 'cli_enrichment');
