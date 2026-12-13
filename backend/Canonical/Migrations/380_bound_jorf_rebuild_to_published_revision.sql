CREATE FUNCTION ingestion.jorf_article_has_later_daily_update(
    text_id text, article_id text, stock_order timestamp, published_through_revision bigint)
RETURNS boolean LANGUAGE sql STABLE PARALLEL SAFE AS $$
    SELECT CASE WHEN $1 IS NOT NULL AND $2 IS NOT NULL AND $3 IS NOT NULL THEN EXISTS (
        SELECT FROM ingestion.nominal_article_scope AS article
        JOIN ingestion.batch AS daily ON daily.id = article.batch_id
        WHERE article.article_id = $2 AND daily.source = 'jorf' AND daily.publication_mode = 'incremental'
          AND daily.publication_scope = '' AND daily.edition_order > $3 AND ($4 IS NULL OR daily.revision <= $4)
        UNION ALL
        SELECT FROM ingestion.nominal_text_scope AS version
        JOIN ingestion.batch AS daily ON daily.id = version.batch_id
        WHERE version.text_id = $1 AND daily.source = 'jorf' AND daily.publication_mode = 'incremental'
          AND daily.publication_scope = '' AND daily.edition_order > $3 AND ($4 IS NULL OR daily.revision <= $4)
    ) END;
$$;

CREATE OR REPLACE FUNCTION ingestion.jorf_article_has_later_daily_update(
    text_id text, article_id text, stock_order timestamp)
RETURNS boolean LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT ingestion.jorf_article_has_later_daily_update($1, $2, $3, NULL::bigint);
$$;
