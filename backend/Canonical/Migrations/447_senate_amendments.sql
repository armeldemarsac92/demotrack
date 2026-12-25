-- The first graph identified a Senate amendment by text and number, across all AMELI rectifications.
-- Keep its raw key for old links, separately from the URI-encoded observation key.
CREATE FUNCTION read_model.legacy_amendment_keys(
    origin text, checksum text, act ingestion.parliament_amendment_observation)
RETURNS TABLE (id text, stable_id text)
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $keys$
    SELECT origin || ':' || encode(sha256(convert_to(origin || ':' || checksum || chr(10) || identity, 'UTF8')), 'hex'),
           origin || ':amendment:' || encode(sha256(convert_to(identity, 'UTF8')), 'hex')
    FROM (SELECT CASE WHEN origin = 'senat-amendments' THEN act.text_key || ':' || act.amendment_number
                      ELSE act.provider_id END AS identity) AS historical
$keys$;

CREATE OR REPLACE VIEW read_model.parliament_amendment AS
SELECT amendment.observation_id, batch.id AS batch_id, batch.source, batch.revision, batch.publication_scope,
       evidence.external_id, amendment.provider_id, amendment.text_key, amendment.amendment_number,
       amendment.filed_on, amendment.result,
       -- An archive link or a split budget number does not identify a reliable HTML page.
       CASE WHEN batch.source = 'assemblee-amendments'
                  AND (amendment.record_url = d.url OR amendment.amendment_number ~ '^I{1,2}-')
                  AND amendment.provider_id ~ '^AMANR5L17[A-Za-z0-9]+$'
           THEN 'https://www.assemblee-nationale.fr/dyn/opendata/' || amendment.provider_id || '.json'
           ELSE amendment.record_url END AS record_url,
       evidence.locator, batch.document_id,
       legacy.id AS legacy_id, legacy.stable_id
FROM ingestion.parliament_amendment_observation AS amendment
JOIN ingestion.parliament_amendment_latest AS latest ON latest.observation_id = amendment.observation_id
    AND NOT latest.removed
JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision) = (amendment.batch_id, latest.source, latest.revision)
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
CROSS JOIN LATERAL (
    SELECT external_id, locator FROM ingestion.public_observation
    WHERE id = amendment.observation_id AND batch_id = batch.id
    LIMIT 1
) AS evidence
JOIN ingestion.document AS d ON d.id = batch.document_id
CROSS JOIN LATERAL read_model.legacy_amendment_keys(batch.source, d.sha256, amendment) AS legacy
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id IN (evidence.external_id, amendment.provider_id)
)
AND NOT EXISTS (
    -- The historical profile exposed both a stable ID and a version within an archive.
    SELECT FROM ingestion.withdrawal AS w
    WHERE w.source = batch.source
      AND w.external_id IN (legacy.id, legacy.stable_id)
)
AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    JOIN ingestion.parliament_amendment_provider_key AS alias
        ON alias.source = withdrawal.source AND alias.provider_id = withdrawal.external_id
    WHERE batch.source = 'senat-amendments' AND withdrawal.source = batch.source
      AND alias.amendment_key = latest.amendment_key
);
