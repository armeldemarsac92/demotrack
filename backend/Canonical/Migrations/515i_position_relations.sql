-- A comparison is an assessment of an earlier exercise, not a new identity
-- or proof of a position. Quotations stay on the revocable analysis attempts.
CREATE TABLE knowledge.position_relation (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    document_id bigint NOT NULL REFERENCES ingestion.document(id),
    previous_id bigint REFERENCES ingestion.position_observation(observation_id),
    candidate integer,
    proposal integer,
    first_attempt uuid REFERENCES knowledge.document_analysis_attempt(id),
    second_attempt uuid REFERENCES knowledge.document_analysis_attempt(id),
    verdict text CHECK (verdict IN ('repetition','nouvel_exercice','rectification','contradiction','incertitude')),
    reason text,
    changed_fields text[] NOT NULL,
    fingerprint text NOT NULL UNIQUE,
    CHECK (first_attempt IS DISTINCT FROM second_attempt OR first_attempt IS NULL),
    CHECK (reason IS NOT NULL OR (candidate > 0 AND previous_id IS NOT NULL AND verdict IS NOT NULL
           AND first_attempt IS NOT NULL AND second_attempt IS NOT NULL)),
    CHECK (changed_fields <@ ARRAY['debut','fin','fonction','organisme'])
);
CREATE INDEX position_relation_document ON knowledge.position_relation(document_id, previous_id);
ALTER TABLE knowledge.position_correction_review
    ADD COLUMN position_relation_id bigint REFERENCES knowledge.position_relation(id);

-- Only an accepted replacement can lead to the previous supporting document.
-- A copy in a later snapshot follows its admitted origin.
CREATE TABLE ingestion.position_revision (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation(observation_id),
    relation_id bigint NOT NULL REFERENCES knowledge.position_relation(id)
);

CREATE FUNCTION read_model.position_revision_evidence(observation bigint)
RETURNS jsonb LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    WITH RECURSIVE chain AS (
        SELECT r.previous_id, r.changed_fields, 1 AS depth
        FROM ingestion.position_revision v
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE v.observation_id = coalesce(
            (SELECT h.origin_id FROM ingestion.position_history h WHERE h.observation_id = $1), $1)
        UNION ALL
        SELECT r.previous_id, r.changed_fields, c.depth + 1
        FROM chain c JOIN ingestion.position_revision v ON v.observation_id = c.previous_id
        JOIN knowledge.position_relation r ON r.id = v.relation_id
        WHERE r.previous_id < c.previous_id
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
