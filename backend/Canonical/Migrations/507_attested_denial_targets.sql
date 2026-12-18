CREATE OR REPLACE FUNCTION ingestion.apply_jorf_changes(incoming uuid) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    outdated bigint[];
    baseline bigint[];
BEGIN
    -- A corrected issuer invalidates the signed mandate, not the
    -- independently cited appointment clause. Leave missing evidence alone.
    WITH issuers AS (
        UPDATE ingestion.nominal_decision_observation p
        SET superseded_issuer = p.cabinet_issuer, cabinet_issuer = NULL
        FROM ingestion.nominal_text_scope version
        JOIN ingestion.batch change ON change.id = version.batch_id, ingestion.batch proof
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND proof.id = p.batch_id AND change.edition_order > proof.edition_order
          AND p.text_id = version.text_id AND p.cabinet_issuer IS NOT NULL AND version.issuer_hash IS NOT NULL
          AND version.issuer_hash <> sha256(convert_to(regexp_replace(
              (p.cabinet_issuer ->> 'authorityExcerpt') || ' ' || (p.cabinet_issuer ->> 'signatureExcerpt'),
              '[[:space:]  ]+', ' ', 'g'), 'UTF8'))
        RETURNING p.batch_id, p.person_key
    ), invalid AS MATERIALIZED (
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.jorf_removed_nominal_object r
        JOIN ingestion.batch change ON change.id = r.batch_id
        JOIN ingestion.nominal_decision_observation p ON p.article_id = r.object_id OR p.text_id = r.object_id
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        WHERE (r.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND change.edition_order >= coalesce(proof.edition_order, p.published_on::timestamp)
        UNION

        -- A refusal must identify the appointment within its own edition,
        -- regardless of which deliveries have reached us so far.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_article_scope article
        JOIN ingestion.batch change ON change.id = article.batch_id
        JOIN ingestion.nominal_decision_observation p USING (article_id, text_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        JOIN ingestion.observation support ON support.id = p.observation_id
        JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (p.batch_id, p.person_key)
        CROSS JOIN LATERAL jsonb_each_text(article.denied_decisions) entry
        JOIN knowledge.document_analysis_binding review ON review.binding_id = entry.value::uuid
        JOIN knowledge.document_analysis_attempt negative ON negative.id = review.attempt_id
        LEFT JOIN ingestion.document doc ON doc.id = review.input_document_id AND p.decision_kind = 'nomination'
        CROSS JOIN LATERAL (
            SELECT (negative.anchored_facts->0->>'passage')::int AS clause,
                   array_positions(article.citations, sha256(convert_to(p.title || E'\n' || p.excerpt, 'UTF8'))) AS anchors
        ) source
        LEFT JOIN knowledge.document_analysis_binding accepted ON accepted.binding_id = p.review_binding_id
        LEFT JOIN knowledge.document_analysis_attempt positive ON positive.id = accepted.attempt_id
        CROSS JOIN LATERAL (
            SELECT array_agg(DISTINCT cited.n) FILTER (WHERE cited.line <> p.excerpt) AS headings,
                   bool_and(stated IS NULL OR cited.line IS NOT NULL) AS compatible,
                   -- A cited date may add context to a reviewed appointment.
                   p.context_excerpt IS NULL
                   OR string_to_array(p.context_excerpt, E'\n') <@ array_agg(cited.line)
                   OR (positive.anchored_facts->0 IS NOT NULL
                       AND bool_and(recorded IS NULL OR cited.line IS NOT NULL)) AS supported
            FROM (VALUES ('portee','qualite'), ('qualite','portee')) fields(component, other)
            CROSS JOIN LATERAL (SELECT negative.anchored_facts->0->>component AS stated,
                                       positive.anchored_facts->0->>component AS recorded) heading
            LEFT JOIN LATERAL (
                -- The two readings may quote different parts of the same line.
                SELECT btrim(regexp_replace(literal, '[[:space:]  ]+', ' ', 'g')) AS line,
                       (citation->>'passage')::int AS n
                FROM jsonb_array_elements(negative.anchored_facts->0->'preuves') citation
                CROSS JOIN LATERAL (SELECT doc.analysis_input->'Passages'->>((citation->>'passage')::int-1) AS literal) evidence
                WHERE (citation->>'passage')::int BETWEEN 2 AND source.clause
                  -- If one component is omitted, the other may cite the
                  -- same line. Its literal must still contain the recorded one.
                  AND strpos(citation->>'citation', coalesce(stated, negative.anchored_facts->0->>other)) > 0
                  AND (recorded IS NULL OR strpos(literal, recorded) > 0)
            ) cited ON cited.line = ANY(array_prepend(p.excerpt, string_to_array(p.context_excerpt, E'\n')))
            WHERE p.decision_kind = 'nomination'
        ) scope
        WHERE article.denied_decisions IS NOT NULL AND review.withdrawn_at IS NULL
          AND (article.batch_id = incoming OR p.batch_id = incoming)
          AND proof.source = 'jorf' AND change.source = proof.source
          AND change.edition_order >= coalesce(proof.edition_order, p.published_on::timestamp)
          AND split_part(entry.key, ':', 1) = p.decision_kind
          AND EXISTS (
              -- Previous refusals and signature delegations can include a locator suffix.
              SELECT FROM unnest(ARRAY['', split_part(support.locator, ' :: ', -1)]) suffix
              WHERE split_part(entry.key, ':', 2) = encode(sha256(convert_to(
                  btrim(concat_ws(' ', name.given_name, name.family_name)) || E'\n' || p.excerpt || suffix, 'UTF8')), 'hex'))
          AND (p.decision_kind <> 'nomination' OR scope.compatible AND scope.supported
            AND article.citations_ordered AND (cardinality(source.anchors) = 1 OR EXISTS (
                -- If the personal clause repeats, at least one literal span
                -- from a cited heading to the clause must occur exactly once.
                SELECT FROM unnest(scope.headings) heading
                WHERE 1 = (
                    SELECT count(*) FROM unnest(source.anchors) anchor
                    WHERE NOT EXISTS (
                        SELECT FROM generate_series(heading, source.clause - 1) n
                        CROSS JOIN LATERAL (SELECT btrim(regexp_replace(doc.analysis_input->'Passages'->>(n-1),
                            '[[:space:]  ]+', ' ', 'g')) AS line) evidence
                        WHERE article.citations[anchor + n - source.clause] IS DISTINCT FROM
                            sha256(convert_to(p.title || E'\n' || line, 'UTF8')))))))
        UNION
        -- A complete, matched article can change text or contradict a passage.
        -- A missed extraction of a still cited passage is not a correction.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_article_scope article
        JOIN ingestion.batch change ON change.id = article.batch_id
        JOIN ingestion.nominal_decision_observation p USING (article_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        WHERE (article.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND change.publication_mode <> 'stock_articles'
          AND change.edition_order > coalesce(proof.edition_order, p.published_on::timestamp)
          -- Legacy V revisions replaced the cited article explicitly and
          -- predate fingerprints. Never restore an earlier reading over one.
          AND (change.publication_mode = 'incremental' AND article.citations IS NULL
              OR article.text_id <> p.text_id OR article.published_on <> p.published_on OR (
              cardinality(article.citations) > 0 AND (
                  NOT ingestion.cites_passage(article.citations, article.citations_ordered, p.title, p.excerpt)
                  OR p.context_excerpt IS NOT NULL AND CASE WHEN p.review_binding_id IS NOT NULL THEN
                      -- Recheck only the cited passages at their offsets from the named line.
                      -- A neighbouring entry can change without cancelling this decision.
                      NOT EXISTS (
                          SELECT FROM knowledge.document_analysis_binding b
                          JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                          JOIN ingestion.document doc ON doc.id = b.input_document_id
                          CROSS JOIN unnest(array_positions(article.citations,
                              sha256(convert_to(p.title || E'\n' || p.excerpt, 'UTF8')))) AS anchor
                          WHERE b.binding_id = p.review_binding_id AND NOT EXISTS (
                              SELECT FROM jsonb_array_elements(a.anchored_facts->0->'preuves') citation
                              CROSS JOIN LATERAL (SELECT (citation->>'passage')::int AS line) cited
                              CROSS JOIN LATERAL (SELECT btrim(regexp_replace(
                                  doc.analysis_input->'Passages'->>(line-1), '[[:space:]  ]+', ' ', 'g')) AS literal) evidence
                              WHERE line > 1 AND (literal IS NULL OR literal = p.excerpt
                                    OR literal = ANY(string_to_array(p.context_excerpt, E'\n')))
                                AND article.citations[anchor + line - (a.anchored_facts->0->>'passage')::int]
                                    IS DISTINCT FROM sha256(convert_to(p.title || E'\n' || literal, 'UTF8'))))
                  ELSE
                      NOT ingestion.cites_passage(article.citations, article.citations_ordered, p.title, p.context_excerpt)
                      OR article.collective_citations IS NOT NULL
                         AND EXISTS (SELECT FROM knowledge.document_analysis_binding b
                                     WHERE b.binding_id = p.analysis_binding_id AND starts_with(b.request_key, 'reading:'))
                         AND NOT sha256(convert_to(p.context_excerpt || E'\n' || p.excerpt, 'UTF8')) = ANY(article.collective_citations)
                  END)))
        UNION
        -- Recheck selected interpretations only when the publisher contradicts
        -- the cited version. An absent attribute never invalidates a proof.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_text_scope version
        JOIN ingestion.batch change ON change.id = version.batch_id
        JOIN ingestion.nominal_decision_observation p USING (text_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        JOIN ingestion.document d ON d.id = proof.document_id
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND (p.analysis_binding_id IS NOT NULL OR proof.publication_mode = 'stock_articles' OR d.version LIKE '%:articles:%')
          AND change.edition_order > proof.edition_order
          AND (version.published_on <> p.published_on OR version.title_hash <> sha256(convert_to(p.title, 'UTF8'))
               OR version.signed_on <> p.signed_on OR version.nor <> p.nor)
    ), affected AS (
        SELECT observation_id FROM invalid
        UNION ALL
        SELECT person.observation_id FROM invalid i
        JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (i.batch_id, i.person_key)
        UNION ALL
        SELECT linked.id
        FROM (
            SELECT batch_id, person_key FROM invalid
            UNION ALL SELECT * FROM issuers
        ) i
        JOIN ingestion.observation_withdrawal_key k ON k.scope = 'observation' AND k.external_id = i.person_key
        JOIN ingestion.observation linked ON linked.id = k.observation_id AND linked.batch_id = i.batch_id
            AND linked.kind IN ('position', 'organization')
    )
    SELECT array_agg(DISTINCT observation_id) INTO outdated FROM affected;
    IF outdated IS NULL THEN RETURN; END IF;

    SELECT array_agg(DISTINCT original.observation_id) INTO baseline
    FROM ingestion.displaced_nominal_decision original
    JOIN read_model.projected_nominal_decision selected ON selected.observation_id = original.selection_id
    WHERE original.selection_id = ANY(outdated);

    PERFORM ingestion.supersede_observations(incoming, outdated, baseline);
END;
$$;
