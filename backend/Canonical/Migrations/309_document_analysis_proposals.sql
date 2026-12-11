ALTER TABLE knowledge.document_analysis_binding
    ADD COLUMN proposal_batch_id uuid REFERENCES ingestion.batch (id),
    ADD CHECK (proposal_batch_id IS NULL OR admitted_batch_id IS NULL);

CREATE FUNCTION knowledge.redact_document_analysis_proposals() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    proposal_batches uuid[];
BEGIN
    SELECT array_agg(DISTINCT batch.id) INTO proposal_batches
    FROM knowledge.document_analysis_binding AS binding
    JOIN ingestion.batch AS batch ON batch.id = binding.proposal_batch_id
    WHERE binding.attempt_id = NEW.id AND batch.source = 'hatvp-mobility-opinions'
      AND batch.publication_scope = binding.request_key || ':responses:' || replace(NEW.id::text, '-', '')
      AND NOT EXISTS (SELECT FROM events.event_journal AS event WHERE event.import_id = batch.id);

    DELETE FROM ingestion.observation_withdrawal_key AS alias USING ingestion.observation AS observed
    WHERE alias.observation_id = observed.id AND observed.batch_id = ANY (proposal_batches)
      AND observed.visibility = 'restricted';

    DELETE FROM ingestion.observation WHERE batch_id = ANY (proposal_batches) AND visibility = 'restricted';
    RETURN NULL;
END;
$$;

CREATE TRIGGER redact_document_analysis_proposals
    AFTER UPDATE OF payload_redacted_at ON knowledge.document_analysis_attempt
    FOR EACH ROW WHEN (OLD.payload_redacted_at IS NULL AND NEW.payload_redacted_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.redact_document_analysis_proposals();
