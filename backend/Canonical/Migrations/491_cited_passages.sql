-- Earlier imports deduplicated the segments. They can disprove a missing
-- line, but do not establish sequence or multiplicity.
ALTER TABLE ingestion.nominal_article_scope ADD COLUMN citations_ordered boolean NOT NULL DEFAULT false;

CREATE FUNCTION ingestion.cites_passage(citations bytea[], citations_ordered boolean, title text, passage text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT CASE WHEN strpos(passage, E'\n') = 0 THEN
        sha256(convert_to(title || E'\n' || passage, 'UTF8')) = ANY(citations)
    ELSE (
        SELECT CASE WHEN NOT citations_ordered THEN parts <@ citations
            ELSE EXISTS (
                SELECT FROM unnest(array_positions(citations, parts[1])) AS start_at
                WHERE citations[start_at:start_at + cardinality(parts) - 1] = parts)
            END
        FROM (SELECT ARRAY(
            SELECT sha256(convert_to(title || E'\n' || line, 'UTF8'))
            FROM unnest(string_to_array(passage, E'\n')) WITH ORDINALITY AS lines(line, n) ORDER BY n
        ) AS parts) fingerprints
    ) END;
$$;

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
                  OR NOT ingestion.cites_passage(article.citations, article.citations_ordered, p.title, p.context_excerpt))))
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
          AND (proof.publication_mode = 'stock_articles' OR d.version LIKE '%:articles:%')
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
