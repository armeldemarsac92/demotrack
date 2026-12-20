-- A hold is reversible. An unanswered question cannot retire a decision
-- or remove the initial fact from the projection.
ALTER TABLE ingestion.position_revision ADD COLUMN suspended_at timestamptz;
CREATE VIEW ingestion.active_position_revision AS
SELECT observation_id, relation_id FROM ingestion.position_revision WHERE suspended_at IS NULL;

CREATE OR REPLACE VIEW ingestion.revised_position AS
SELECT r.previous_id AS observation_id FROM ingestion.active_position_revision v
JOIN knowledge.position_relation r ON r.id = v.relation_id
WHERE r.verdict = 'rectification' AND r.reason IS NULL AND r.previous_id IS NOT NULL;

CREATE OR REPLACE FUNCTION read_model.position_revision_evidence(observation bigint)
RETURNS jsonb LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    WITH RECURSIVE chain AS (
        SELECT r.previous_id, r.changed_fields, 1 AS depth, ARRAY[v.observation_id,r.previous_id] AS visited
        FROM ingestion.active_position_revision v
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE v.observation_id = coalesce(
            (SELECT h.origin_id FROM ingestion.position_history h WHERE h.observation_id = $1), $1)
        UNION ALL
        SELECT r.previous_id, r.changed_fields, c.depth + 1, array_append(c.visited,r.previous_id)
        FROM chain c JOIN ingestion.active_position_revision v ON v.observation_id = c.previous_id
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE NOT (r.previous_id = ANY(c.visited))
    )
    SELECT jsonb_agg(jsonb_build_object(
        'title', d.title, 'producer', d.producer, 'url', d.url, 'license', d.license,
        'sha256', d.sha256, 'locator', o.locator, 'version', d.version,
        'collectedAt', d.collected_at, 'publishedAt', d.published_on,
        'correctedFields', c.changed_fields) ORDER BY c.depth)
    FROM chain c
    JOIN LATERAL (SELECT locator FROM ingestion.public_observation WHERE id = c.previous_id LIMIT 1) o ON true
    JOIN ingestion.observation_document l ON l.observation_id = c.previous_id
    JOIN ingestion.document d ON d.id = l.document_id
    WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
$$;

-- Replacing the collection cursor must not erase a still authorized,
-- unfinished reading. The input and the original rights stay on the document.
CREATE TABLE ingestion.deferred_biography_notice (
    input_id bigint PRIMARY KEY REFERENCES ingestion.document(id),
    source text NOT NULL REFERENCES ingestion.source(key),
    fingerprint text NOT NULL,
    captured_at timestamptz NOT NULL,
    received integer CHECK (received >= 0)
);
CREATE INDEX deferred_notices_by_source ON ingestion.deferred_biography_notice(source, captured_at, fingerprint);

-- Some old admissions closed after independent facts were published, even
-- though a comparison was interrupted. Only reopen the local work item.
-- The paid requests and their reservations retain their original states.
WITH latest AS (
    SELECT DISTINCT ON (r.document_id, r.previous_id, r.proposal)
        r.document_id, r.reason, r.first_attempt, r.second_attempt
    FROM knowledge.position_relation r
    JOIN ingestion.document d ON d.id = r.document_id
    JOIN ingestion.available_document_reading eligible ON eligible.id = d.id
    WHERE d.version LIKE 'biography-reading:%' AND d.analysis_input->>'Subject' IS NOT NULL
    ORDER BY r.document_id, r.previous_id, r.proposal, r.id DESC
)
UPDATE knowledge.enrichment_request request
SET next_attempt_at = statement_timestamp()
WHERE request.kind = 'document-admission' AND request.next_attempt_at IS NULL
  AND EXISTS (
      SELECT FROM latest l WHERE request.request_key = l.document_id::text
        AND l.reason NOT IN ('overflow','partial-review')
        AND (l.first_attempt IS NULL OR l.second_attempt IS NULL OR l.reason = 'evidence-unavailable'));

-- An automatic correction may already have displaced a fact while an older
-- edition was waiting. Schedule it for review too. Authorization, competition
-- and the decision itself are rechecked by the normal admission service.
WITH outstanding AS (
    SELECT d.id, d.source, d.analysis_input->>'BiographyId' AS subject
    FROM knowledge.enrichment_request request
    JOIN ingestion.document d ON request.request_key = d.id::text
    JOIN ingestion.available_document_reading eligible ON eligible.id = d.id
    WHERE request.kind = 'document-admission' AND request.next_attempt_at IS NOT NULL
      AND d.version LIKE 'biography-reading:%' AND d.analysis_input->>'Subject' IS NOT NULL
)
UPDATE knowledge.enrichment_request request
SET next_attempt_at = statement_timestamp()
FROM knowledge.position_correction_review review
JOIN ingestion.position_revision revision ON revision.relation_id = review.position_relation_id
JOIN ingestion.document d ON d.id = review.document_id
JOIN ingestion.available_document_reading eligible ON eligible.id = d.id
WHERE request.kind = 'document-admission' AND request.next_attempt_at IS NULL
  AND request.request_key = d.id::text AND review.state = 'confirmed'
  AND d.version LIKE 'biography-reading:%'
  AND EXISTS (SELECT FROM outstanding p WHERE p.source = d.source AND p.id < d.id
      AND p.subject = d.analysis_input->>'BiographyId');

UPDATE ingestion.biography_capture c SET completed = false
WHERE c.completed AND EXISTS (
    SELECT FROM unnest(c.members) m(id)
    JOIN knowledge.enrichment_request request
      ON request.kind = 'document-admission' AND request.request_key = m.id::text
    WHERE request.next_attempt_at IS NOT NULL);

-- Older captures kept the document, its collection digest and its admission
-- request. Their original collection size is unknown.
INSERT INTO ingestion.deferred_biography_notice(input_id, source, fingerprint, captured_at)
SELECT d.id, d.source, d.analysis_input->>'ArchiveSha256', d.collected_at
FROM ingestion.document d
JOIN ingestion.biography_capture active ON active.source = d.source
JOIN knowledge.enrichment_request request
  ON request.kind = 'document-admission' AND request.request_key = d.id::text
WHERE d.version LIKE 'biography-reading:%' AND request.next_attempt_at IS NOT NULL
  AND d.analysis_input->>'ArchiveSha256' IS NOT NULL
  AND d.analysis_input->>'BiographyId' IS NOT NULL
  AND d.analysis_input->>'Subject' IS NOT NULL
  AND NOT EXISTS (
      SELECT FROM ingestion.document member
      WHERE member.id = ANY(active.members)
        AND member.sha256 = d.sha256
        AND member.analysis_input - 'ArchiveSha256' = d.analysis_input - 'ArchiveSha256')
  AND EXISTS (SELECT FROM ingestion.available_document_reading WHERE id = d.id);

CREATE VIEW ingestion.biography_reading_member AS
SELECT c.source, c.fingerprint, unnest(c.members) AS input_id
FROM ingestion.biography_capture c WHERE c.ready
UNION ALL
SELECT source, fingerprint, input_id FROM ingestion.deferred_biography_notice;
