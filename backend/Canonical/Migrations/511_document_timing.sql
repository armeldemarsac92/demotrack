-- Each assertion pins a register and the exact pairs of receipts selected by the
-- common coverage policy. Text stays in the revocable, authorized captures.
CREATE TABLE knowledge.document_timing (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    batch_id uuid NOT NULL REFERENCES ingestion.batch,
    document_key text NOT NULL,
    sections text[] NOT NULL,
    origin text NOT NULL CHECK (origin IN ('archived', 'corroborated')),
    readings uuid[] NOT NULL DEFAULT '{}',
    checks uuid[] NOT NULL DEFAULT '{}',
    observed_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
    CHECK (cardinality(sections) > 0 AND array_position(sections, NULL) IS NULL),
    CHECK (cardinality(readings) = cardinality(checks)
        AND array_position(readings, NULL) IS NULL AND array_position(checks, NULL) IS NULL
        AND cardinality(readings) = CASE WHEN origin = 'archived' THEN 0 ELSE cardinality(sections) END)
);
CREATE INDEX document_timing_scope ON knowledge.document_timing (batch_id, document_key);

-- Older editions attest to the register, without two independent semantic
-- reviews or retained full-text citations. Keep their original provenance.
INSERT INTO knowledge.document_timing(batch_id, document_key, sections, origin, observed_at)
SELECT DISTINCT d.batch_id, d.text_id, a.articles, 'archived', doc.collected_at
FROM ingestion.archived_act_silence a
JOIN ingestion.nominal_decision_observation d USING (observation_id)
JOIN ingestion.batch b ON b.id = d.batch_id
JOIN ingestion.document doc ON doc.id = b.document_id;

CREATE VIEW knowledge.available_timing_reading AS
SELECT b.binding_id, b.input_document_id, b.attempt_id, a.conversion_generation, input.sha256,
       input.analysis_input ->> 'BatchId' AS batch_key, input.analysis_input ->> 'TextId' AS document_key,
       input.analysis_input ->> 'ArticleId' AS section, input.analysis_input ->> 'Path' AS locator,
       input.analysis_input ->> 'ArchiveSha256' AS archive_sha256,
       a.anchored_facts -> 0 ->> 'verdict' AS verdict, a.anchored_facts -> 0 -> 'preuves' AS citations
FROM knowledge.document_analysis_binding b
JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
JOIN ingestion.available_document_reading input ON input.id = b.input_document_id
JOIN knowledge.enrichment_request q ON q.kind = 'document-facts'
    AND (q.input_revision, q.request_key) = (b.input_document_id, substring(b.request_key FROM 9))
WHERE b.withdrawn_at IS NULL AND a.contract_version = 'verified-decisions-v1'
  AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
  AND a.conversion_generation = q.documentary_generation AND q.outcome = 'verified';

-- The previous check remains a restriction on edition changes, withdrawals
-- and contrary evidence. It cannot confer a positive assertion by itself.
ALTER FUNCTION ingestion.silent_act_articles(bigint) RENAME TO eligible_act_articles;

CREATE FUNCTION ingestion.act_timing_evidence(observation bigint)
RETURNS SETOF knowledge.document_timing
LANGUAGE plpgsql STABLE ROWS 1 SET jit TO off SET plan_cache_mode TO force_generic_plan AS $$
DECLARE
    eligible text[] := ingestion.eligible_act_articles(observation);
BEGIN
    IF eligible IS NULL THEN RETURN; END IF;
    RETURN QUERY
        SELECT t.*
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.batch b ON b.id = d.batch_id
        JOIN ingestion.document doc ON doc.id = b.document_id
        JOIN ingestion.batch edition ON edition.source = b.source
            AND edition.edition_order = coalesce(b.edition_order, d.published_on::timestamp)
        JOIN ingestion.document archive ON archive.id = edition.document_id AND archive.sha256 = doc.sha256
        JOIN knowledge.document_timing t ON (t.batch_id, t.document_key, t.sections) = (edition.id, d.text_id, eligible)
        WHERE d.observation_id = observation AND d.article_id = ANY(eligible)
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = archive.id)
          AND ((t.origin = 'archived' AND t.batch_id = d.batch_id AND EXISTS (
              SELECT FROM ingestion.archived_act_silence a WHERE a.observation_id = observation AND a.articles = eligible))
            OR (t.origin = 'corroborated' AND NOT EXISTS (
                SELECT FROM unnest(t.sections, t.readings, t.checks) p(section, reading, verification)
                WHERE NOT EXISTS (
                    SELECT FROM knowledge.available_timing_reading r
                    JOIN knowledge.available_timing_reading v ON v.input_document_id = r.input_document_id
                    WHERE (r.binding_id, v.binding_id) = (p.reading, p.verification)
                      AND (r.batch_key, r.document_key, r.section, r.archive_sha256) =
                          (t.batch_id::text, t.document_key, p.section, archive.sha256)
                      AND r.verdict = 'sans_mention' AND v.verdict = 'sans_mention'
                )
            )))
        ORDER BY t.origin = 'corroborated' DESC, t.observed_at DESC, t.id
        LIMIT 1;
END;
$$;

CREATE FUNCTION ingestion.silent_act_articles(observation bigint) RETURNS text[]
LANGUAGE sql STABLE AS $$
    SELECT sections FROM ingestion.act_timing_evidence(observation);
$$;
