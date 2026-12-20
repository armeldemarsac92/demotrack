-- A public graph proof can check the same document repeatedly while resolving
-- its endpoints and supports. Compute its deterministic keys when the document
-- is written, and join them against the live withdrawal register on every read.
-- Any migration changing edition_keys or its dependent functions must also
-- recompute the generated column for existing documents.
ALTER TABLE ingestion.document ADD COLUMN withdrawal_keys text[] GENERATED ALWAYS AS
    (ingestion.edition_keys(source, external_id, version, sha256, url) || withdrawal_aliases) STORED;

CREATE OR REPLACE VIEW ingestion.withdrawn_document AS
SELECT d.id, d.source, w.external_id AS withdrawal_key
FROM ingestion.document d
JOIN ingestion.withdrawal w ON w.source = d.source AND w.scope = 'document'
  AND w.external_id = ANY(d.withdrawal_keys);

-- A single withdrawn attachment can cover a whole catalogue. The mandate
-- eligibility check must stay selective for each affected observation.
CREATE INDEX position_batch_kind_idx ON ingestion.position_observation(batch_id, position_kind);
