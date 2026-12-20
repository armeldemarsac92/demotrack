-- The catalogue describes candidate references. A lead-specific traversal
-- records the examined catalogue and document editions after each article.
CREATE TABLE knowledge.professional_search_progress (
    kind text NOT NULL,
    request_key text NOT NULL,
    input_revision bigint NOT NULL,
    documentary_generation bigint NOT NULL,
    reference text NOT NULL CHECK (btrim(reference) <> ''),
    catalogue_version text NOT NULL CHECK (btrim(catalogue_version) <> ''),
    document_ref text,
    document_sha256 text,
    outcome text NOT NULL CHECK (outcome IN ('captured', 'transfer-pending', 'metadata-only', 'withdrawn', 'incomplete-search')),
    checked_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    PRIMARY KEY (kind, request_key, reference),
    FOREIGN KEY (kind, request_key) REFERENCES knowledge.enrichment_request (kind, request_key) ON DELETE CASCADE,
    CHECK ((outcome = 'incomplete-search') = (document_ref IS NULL AND document_sha256 IS NULL)),
    CHECK ((document_ref IS NULL) = (document_sha256 IS NULL))
);

-- These requests were stopped by the old three-article limit. They still
-- need a complete traversal, starting as soon as the current lease permits.
UPDATE knowledge.enrichment_request
SET outcome = 'search-partial', attempts = 0, next_attempt_at = statement_timestamp()
WHERE kind = 'groupe-sos-news' AND outcome = 'search-capacity'
  AND (lease_expires_at IS NULL OR lease_expires_at <= statement_timestamp());
