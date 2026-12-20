-- Existing receipts cover whole editions. New ones cover one independently verified occurrence.
ALTER TABLE ingestion.professional_publication_receipt
    DROP CONSTRAINT professional_publication_receipt_input_id_key,
    ADD COLUMN occurrence_key text,
    ADD UNIQUE NULLS NOT DISTINCT (input_id, occurrence_key);

-- A candidate can be a competing correction target even when no occurrence
-- of this edition has yet been admitted. Keep this work separate from proofs.
CREATE TABLE knowledge.pending_publication_review (
    input_id bigint PRIMARY KEY REFERENCES ingestion.document(id),
    publication_key text NOT NULL,
    pending_holders text[] NOT NULL CHECK (cardinality(pending_holders) > 0)
);
CREATE INDEX pending_publication_edition ON knowledge.pending_publication_review(publication_key);

-- One normalization can support several releases, and a single independent answer
-- can cover several literal occurrences. Keep the exact bindings for each receipt.
CREATE TABLE knowledge.position_review_binding (
    batch_id uuid NOT NULL REFERENCES ingestion.batch(id),
    binding_id uuid NOT NULL REFERENCES knowledge.document_analysis_binding(binding_id),
    PRIMARY KEY (batch_id, binding_id)
);
CREATE INDEX position_review_binding_by_reading ON knowledge.position_review_binding(binding_id);

-- Older receipts stored only the release of the profile. The legal notice
-- is a different input, shared by every profile from that publisher.
WITH direct AS (
    SELECT receipt.batch_id, reading.binding_id, reading.input_document_id, attempt.raw_attempt_id
    FROM ingestion.professional_publication_receipt receipt
    JOIN ingestion.batch batch ON batch.id = receipt.batch_id
    JOIN knowledge.document_analysis_binding reading
      ON reading.admitted_batch_id = receipt.batch_id
      OR (reading.input_document_id = receipt.publisher_id AND reading.bound_at <= batch.accepted_at)
    JOIN knowledge.document_analysis_attempt attempt ON attempt.id = reading.attempt_id
    WHERE attempt.contract_version IN ('normalized-facts-v1', 'verified-decisions-v1')
)
INSERT INTO knowledge.position_review_binding(batch_id, binding_id)
SELECT batch_id, binding_id FROM direct
UNION
SELECT d.batch_id, raw.binding_id FROM direct d
JOIN knowledge.document_analysis_binding raw
  ON (raw.input_document_id, raw.attempt_id) = (d.input_document_id, d.raw_attempt_id);

-- A withdrawal may already have been delivered before this upgrade.
SELECT ingestion.supersede_observations(receipt.batch_id, array_agg(proof.id))
FROM ingestion.professional_publication_receipt receipt
JOIN ingestion.observation proof ON proof.batch_id = receipt.batch_id AND proof.visibility = 'public'
WHERE EXISTS (
    SELECT FROM knowledge.position_review_binding link
    JOIN knowledge.document_analysis_binding reading USING (binding_id)
    WHERE link.batch_id = receipt.batch_id AND reading.withdrawn_at IS NOT NULL
)
GROUP BY receipt.batch_id;

CREATE FUNCTION knowledge.retire_position_review() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        SELECT receipt.batch_id, array_agg(proof.id) AS ids
        FROM knowledge.position_review_binding receipt
        JOIN ingestion.observation proof ON proof.batch_id = receipt.batch_id
        WHERE receipt.binding_id = OLD.binding_id
        GROUP BY receipt.batch_id
    LOOP
        PERFORM ingestion.supersede_observations(affected.batch_id, affected.ids);
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE TRIGGER retire_position_review AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.retire_position_review();
