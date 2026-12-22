-- A technical receipt may be the latest edition of a key without
-- providing another independent assertion of the same original filing.
ALTER TABLE ingestion.filing_edition
    ADD COLUMN notice_copy boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT filing_notice_copy CHECK (NOT notice_copy OR NOT (active OR notice_disputed));

DROP INDEX ingestion.filing_latest_record;
CREATE UNIQUE INDEX filing_latest_record ON ingestion.filing_edition (source, record_key)
    WHERE active OR notice_disputed OR notice_copy;

ALTER TABLE knowledge.filing_notice_transition
    ADD COLUMN notice_copy boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT filing_notice_status CHECK (NOT (notice_copy AND disputed));
