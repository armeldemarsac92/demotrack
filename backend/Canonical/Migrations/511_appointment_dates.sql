-- Article coverage is structural. Absence of an effective date is a separate
-- assertion, backed by an independent reading of every article in that edition.
ALTER TABLE ingestion.nominal_text_scope ADD COLUMN act_articles text[],
    ADD CONSTRAINT nominal_act_articles_valid CHECK (array_position(act_articles, NULL) IS NULL);
ALTER TABLE ingestion.nominal_article_scope ADD COLUMN timing_reviews uuid[] NOT NULL DEFAULT '{}';
CREATE INDEX nominal_act_changes ON ingestion.nominal_article_scope(text_id, batch_id) WHERE citations IS NOT NULL;

-- Only the historical register stored a typed whole-act attestation on the observation.
CREATE VIEW ingestion.archived_act_silence AS
SELECT NULL::bigint AS observation_id, NULL::text[] AS articles WHERE false;
DO $$
BEGIN
    IF to_regclass('read_model.government_nominal_decision_proof') IS NOT NULL THEN
        CREATE OR REPLACE VIEW ingestion.archived_act_silence AS
        SELECT d.observation_id, d.government_act_article_ids AS articles
        FROM ingestion.nominal_decision_observation d
        WHERE d.government_act_silent AND cardinality(d.government_act_article_ids) > 0
          AND NOT EXISTS (SELECT FROM ingestion.holder_appointment_restriction r
                          WHERE r.observation_id = d.observation_id);
    END IF;
END;
$$;

-- A re-reading is usable only while the original authorized article, its
-- binding and the verified result of this question are still available.
CREATE VIEW ingestion.verified_act_timing AS
SELECT part.batch_id, part.text_id, part.article_id, part.citations,
       a.anchored_facts -> 0 ->> 'verdict' AS verdict
FROM ingestion.nominal_article_scope part
JOIN knowledge.document_analysis_binding b ON b.binding_id = ANY(part.timing_reviews)
JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
JOIN ingestion.available_document_reading input ON input.id = b.input_document_id
JOIN knowledge.enrichment_request q ON q.kind = 'document-facts'
    AND (q.input_revision, q.request_key) = (b.input_document_id, substring(b.request_key FROM 9))
WHERE cardinality(part.timing_reviews) > 0 AND b.withdrawn_at IS NULL
  AND input.analysis_input ->> 'BatchId' = part.batch_id::text
  AND input.analysis_input ->> 'ArticleId' = part.article_id
  AND input.analysis_input ->> 'TextId' = part.text_id
  AND a.contract_version = 'verified-decisions-v1'
  AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
  AND a.conversion_generation = q.documentary_generation AND q.outcome = 'verified';

CREATE INDEX nominal_act_timing ON ingestion.nominal_article_scope(text_id, article_id)
    WHERE cardinality(timing_reviews) > 0;

-- Called for a single public nomination. This fact qualifies use of the
-- signature as a comparison point, never as an explicit effective date.
CREATE FUNCTION ingestion.silent_act_articles(observation bigint) RETURNS text[]
LANGUAGE plpgsql STABLE SET jit TO off SET plan_cache_mode TO force_generic_plan AS $$
BEGIN
    RETURN (WITH decision AS MATERIALIZED (
        SELECT d.observation_id, d.batch_id, d.text_id, d.article_id, b.source,
               coalesce(b.edition_order, d.published_on::timestamp) AS edition, doc.sha256
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.public_observation visible ON visible.id = d.observation_id
        JOIN ingestion.batch b ON b.id = d.batch_id
        JOIN ingestion.document doc ON doc.id = b.document_id
        WHERE d.observation_id = $1 AND d.decision_kind = 'nomination'
          AND d.effective_on IS NULL AND d.signed_on <= d.published_on
    ), coverage AS (
        SELECT d.batch_id, a.articles
        FROM decision d JOIN ingestion.archived_act_silence a USING (observation_id)
        UNION ALL
        SELECT first.batch_id, first.act_articles
        FROM decision d
        JOIN ingestion.nominal_text_scope first USING (text_id)
        JOIN ingestion.batch origin ON origin.id = first.batch_id
        JOIN ingestion.document archive ON archive.id = origin.document_id
        WHERE d.article_id = ANY(first.act_articles) AND origin.source = d.source
          AND origin.edition_order = d.edition AND archive.sha256 = d.sha256
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = archive.id)
          AND NOT EXISTS (
              SELECT FROM unnest(first.act_articles) AS required(id)
              WHERE NOT EXISTS (
                  SELECT FROM ingestion.verified_act_timing part
                  WHERE (part.batch_id, part.text_id, part.article_id) = (first.batch_id, first.text_id, required.id)
                    AND part.verdict = 'sans_mention'
              )
          )
    )
    SELECT proof.articles FROM coverage proof CROSS JOIN decision d
    WHERE NOT EXISTS (
        SELECT FROM ingestion.nominal_decision_observation known
        JOIN ingestion.public_observation visible ON visible.id = known.observation_id
        JOIN ingestion.batch origin ON origin.id = known.batch_id
        JOIN ingestion.document archive ON archive.id = origin.document_id
        WHERE known.text_id = d.text_id AND known.effective_on IS NOT NULL AND origin.source = d.source
          AND (coalesce(origin.edition_order, known.published_on::timestamp) >= d.edition OR archive.sha256 = d.sha256)
    ) AND NOT EXISTS (
        -- A mention in a later edition, or a dissenting reading of the same
        -- passages, precludes a supplement asserting silence from another receipt.
        SELECT FROM ingestion.verified_act_timing dissent
        JOIN ingestion.batch origin ON origin.id = dissent.batch_id
        LEFT JOIN ingestion.nominal_article_scope original ON original.batch_id = proof.batch_id
            AND original.text_id = d.text_id AND original.article_id = dissent.article_id
        WHERE dissent.text_id = d.text_id AND origin.source = d.source AND dissent.verdict = 'mention'
          AND (origin.edition_order >= d.edition OR dissent.citations = original.citations)
    ) AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal w
        WHERE w.source = d.source AND w.scope = 'document'
          AND (w.external_id = ANY(proof.articles) OR w.external_id = ANY(ARRAY(
              SELECT 'https://www.legifrance.gouv.fr/jorf/article_jo/' || article FROM unnest(proof.articles) article)))
    ) AND NOT EXISTS (
        SELECT FROM ingestion.jorf_removed_nominal_object r JOIN ingestion.batch change ON change.id = r.batch_id
        WHERE change.source = d.source AND change.edition_order >= d.edition
          AND (r.object_id = d.text_id OR r.object_id = ANY(proof.articles))
    ) AND NOT EXISTS (
        SELECT FROM ingestion.nominal_article_scope changed
        JOIN ingestion.batch newer ON newer.id = changed.batch_id
        LEFT JOIN ingestion.nominal_article_scope original ON original.batch_id = proof.batch_id
            AND original.text_id = d.text_id AND original.article_id = changed.article_id
        WHERE newer.source = d.source AND newer.edition_order > d.edition AND changed.citations IS NOT NULL
          AND (changed.text_id = d.text_id OR changed.article_id = ANY(proof.articles))
          AND (changed.text_id <> d.text_id OR NOT changed.article_id = ANY(proof.articles)
               OR changed.citations IS DISTINCT FROM original.citations)
    )
    AND NOT EXISTS (
        SELECT FROM ingestion.nominal_text_scope changed
        JOIN ingestion.batch newer ON newer.id = changed.batch_id
        WHERE changed.text_id = d.text_id AND newer.source = d.source AND newer.edition_order > d.edition
          AND changed.act_articles IS NOT NULL AND changed.act_articles IS DISTINCT FROM proof.articles
    )
    LIMIT 1);
END;
$$;
