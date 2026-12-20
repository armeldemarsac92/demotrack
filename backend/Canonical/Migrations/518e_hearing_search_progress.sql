-- A search cycle uses a fixed public-name query and period. Checkpoints are
-- written only by the holder of the current enrichment lease.
CREATE TABLE knowledge.parliamentary_hearing_search_progress (
    kind text NOT NULL CHECK (kind IN ('assemblee-affiliation-search', 'senate-affiliation-search')),
    request_key text NOT NULL,
    input_revision bigint NOT NULL,
    documentary_generation bigint NOT NULL,
    lead_signature text NOT NULL,
    after_on date NOT NULL,
    through_on date NOT NULL,
    stage text NOT NULL CHECK (stage IN ('assembly', 'senate-global', 'senate-reports', 'senate-minutes')),
    assembly_page text,
    senate_offset integer NOT NULL CHECK (senate_offset >= 0),
    expected_total integer CHECK (expected_total >= 0),
    result_ids text[] NOT NULL,
    mention_document_ids bigint[] NOT NULL,
    PRIMARY KEY (kind, request_key),
    FOREIGN KEY (kind, request_key) REFERENCES knowledge.enrichment_request (kind, request_key) ON DELETE CASCADE
);
