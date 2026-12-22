-- A blocked edition is still the latest receipt for its key. It cannot
-- support a public assertion or be displaced by a replay of an older one.
ALTER TABLE ingestion.filing_edition
    ADD COLUMN notice_disputed boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT filing_disputed_notice CHECK
        (NOT notice_disputed OR NOT active);

CREATE UNIQUE INDEX filing_latest_record ON ingestion.filing_edition (source, record_key)
    WHERE active OR notice_disputed;
DROP INDEX ingestion.filing_current_record;

-- Notice references already include the issuing authority. Two adapters
-- can therefore deliver competing records for the same original notice.
CREATE INDEX filing_notice_holders ON ingestion.filing_edition (notice_fingerprint)
    WHERE notice_fingerprint IS NOT NULL;
CREATE INDEX filing_record_history ON ingestion.filing_edition (source, record_key);
DROP INDEX ingestion.filing_notice_lookup;

CREATE TABLE knowledge.filing_notice_transition (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    edition_id bigint NOT NULL REFERENCES ingestion.filing_edition ON DELETE CASCADE,
    disputed boolean NOT NULL,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
