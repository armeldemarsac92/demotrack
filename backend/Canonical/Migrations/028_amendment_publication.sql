CREATE TABLE ingestion.parliament_amendment_provider_key (
    source text NOT NULL REFERENCES ingestion.source (key),
    provider_id text NOT NULL CHECK (provider_id <> ''),
    amendment_key text NOT NULL CHECK (amendment_key <> ''),
    PRIMARY KEY (source, provider_id)
);

INSERT INTO ingestion.parliament_amendment_provider_key (source, provider_id, amendment_key)
SELECT DISTINCT batch.source, amendment.provider_id, proof.external_id
FROM ingestion.parliament_amendment_observation AS amendment
JOIN ingestion.batch AS batch ON batch.id = amendment.batch_id
JOIN ingestion.observation AS proof ON proof.id = amendment.observation_id;

CREATE INDEX parliament_amendment_provider_stable_idx
    ON ingestion.parliament_amendment_provider_key (source, amendment_key, provider_id);

ALTER TABLE ingestion.parliament_amendment_latest ADD COLUMN removed boolean NOT NULL DEFAULT false;
CREATE INDEX parliament_amendment_latest_batch_idx
    ON ingestion.parliament_amendment_latest (source, batch_id);

ALTER TABLE ingestion.parliament_amendment_author ADD COLUMN provider_rank integer;

CREATE OR REPLACE VIEW read_model.parliament_amendment AS
SELECT amendment.observation_id, batch.id AS batch_id, batch.source, batch.revision, batch.publication_scope,
       evidence.external_id, amendment.provider_id, amendment.text_key, amendment.amendment_number,
       amendment.filed_on, amendment.result, amendment.record_url, evidence.locator, batch.document_id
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
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id IN (evidence.external_id, amendment.provider_id)
)
AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    JOIN ingestion.parliament_amendment_provider_key AS alias
        ON alias.source = withdrawal.source AND alias.provider_id = withdrawal.external_id
    WHERE batch.source = 'senat-amendments' AND withdrawal.source = batch.source
      AND alias.amendment_key = latest.amendment_key
);

CREATE OR REPLACE VIEW read_model.parliament_amendment_author AS
SELECT author.*
FROM ingestion.parliament_amendment_author AS author
CROSS JOIN LATERAL (
    SELECT source
    FROM read_model.parliament_amendment
    WHERE batch_id = author.batch_id AND observation_id = author.amendment_id
    LIMIT 1
) AS amendment
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = amendment.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = author.external_id
)
AND NOT ingestion.parliament_actor_withdrawn(amendment.source, author.actor_key);
