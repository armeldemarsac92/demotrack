ALTER TABLE ingestion.batch
    DROP CONSTRAINT batch_publication_mode_check,
    ADD CONSTRAINT batch_publication_mode_check
        CHECK (publication_mode IN ('snapshot', 'incremental', 'stock_articles')),
    ADD COLUMN jorf_stock_article_base_id uuid REFERENCES ingestion.batch (id),
    ADD CONSTRAINT batch_jorf_stock_article_base_check CHECK (
        (publication_mode = 'stock_articles') = (jorf_stock_article_base_id IS NOT NULL)
        AND (publication_mode <> 'stock_articles' OR (
            source = 'jorf' AND publication_scope = '' AND edition_order IS NOT NULL
            AND coverage_start IS NULL AND coverage_end IS NULL AND NOT nominal_text_scope_complete
        ))
    );

CREATE INDEX batch_jorf_stock_article_base_idx
    ON ingestion.batch (jorf_stock_article_base_id, revision) WHERE publication_mode = 'stock_articles';
CREATE INDEX nominal_article_scope_article_idx
    ON ingestion.nominal_article_scope (article_id, batch_id);
CREATE INDEX nominal_text_scope_text_idx
    ON ingestion.nominal_text_scope (text_id, batch_id);

CREATE FUNCTION ingestion.jorf_article_has_later_daily_update(text_id text, article_id text, stock_order timestamp)
RETURNS boolean LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.nominal_article_scope AS article
        JOIN ingestion.batch AS daily ON daily.id = article.batch_id
        WHERE article.article_id = $2 AND daily.source = 'jorf' AND daily.publication_mode = 'incremental'
          AND daily.publication_scope = '' AND daily.edition_order > $3
        UNION ALL
        SELECT FROM ingestion.nominal_text_scope AS version
        JOIN ingestion.batch AS daily ON daily.id = version.batch_id
        WHERE version.text_id = $1 AND daily.source = 'jorf' AND daily.publication_mode = 'incremental'
          AND daily.publication_scope = '' AND daily.edition_order > $3
    );
$$;
