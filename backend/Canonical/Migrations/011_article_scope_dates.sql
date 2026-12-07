ALTER TABLE ingestion.nominal_article_scope ADD COLUMN published_on date;

-- Historical scopes with no dated decision in the same batch have no reliable publication date.
WITH dated_articles AS (
    SELECT scope.batch_id, scope.text_id, scope.article_id, min(decision.published_on) AS published_on
    FROM ingestion.nominal_article_scope AS scope
    JOIN ingestion.nominal_decision_observation AS decision USING (batch_id, text_id, article_id)
    GROUP BY scope.batch_id, scope.text_id, scope.article_id
    HAVING min(decision.published_on) = max(decision.published_on)
)
UPDATE ingestion.nominal_article_scope AS scope
SET published_on = dated_articles.published_on
FROM dated_articles
WHERE (scope.batch_id, scope.text_id, scope.article_id) =
      (dated_articles.batch_id, dated_articles.text_id, dated_articles.article_id);

CREATE INDEX nominal_article_scope_undated_idx ON ingestion.nominal_article_scope (text_id, article_id, batch_id)
    WHERE published_on IS NULL;
