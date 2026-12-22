-- A withdrawn notice may have no document or observation. The digest
-- prevents its public identifier from being reused under another key.
ALTER TABLE ingestion.filing_edition ADD COLUMN notice_fingerprint bytea;

CREATE INDEX filing_notice_lookup ON ingestion.filing_edition (source, notice_fingerprint)
    WHERE notice_fingerprint IS NOT NULL;
