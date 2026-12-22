-- Work in progress is independent from the evidence that is currently
-- publishable. A pending read never supersedes a confirmed edition.
CREATE TABLE ingestion.pending_filing (
    source text NOT NULL,
    record_key text NOT NULL,
    PRIMARY KEY (source, record_key)
);
