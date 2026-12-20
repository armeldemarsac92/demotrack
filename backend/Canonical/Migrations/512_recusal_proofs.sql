INSERT INTO ingestion.source (key) VALUES ('recusals'), ('recusals-stock') ON CONFLICT DO NOTHING;

DO $$
DECLARE previous text;
BEGIN
    SELECT pg_get_expr(conbin, conrelid) INTO previous FROM pg_constraint
    WHERE conrelid = 'ingestion.observation'::regclass AND conname = 'observation_kind_check';
    IF strpos(previous, '''recusal''') > 0 THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check;
    EXECUTE format('ALTER TABLE ingestion.observation ADD CONSTRAINT observation_kind_check CHECK ((%s) OR kind = %L)',
        previous, 'recusal');
END;
$$;

CREATE TABLE IF NOT EXISTS ingestion.recusal_observation (
    observation_id bigint PRIMARY KEY,
    batch_id uuid NOT NULL,
    kind text GENERATED ALWAYS AS ('recusal') STORED,
    act_number text NOT NULL CHECK (act_number ~ '^[0-9]{4}-[0-9]+$'),
    role text NOT NULL CHECK (role <> ''),
    signed_on date NOT NULL,
    reference_url text NOT NULL CHECK (reference_url <> ''),
    reference_key text NOT NULL CHECK (reference_key <> ''),
    scope text,
    transfer_to text,
    effective_on date,
    excerpt text,
    text_id text,
    nor text,
    article_id text,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    CHECK (article_id IS NULL OR (article_id ~ '^JORFARTI[0-9]{12}$' AND text_id ~ '^JORFTEXT[0-9]{12}$'
        AND excerpt <> '')),
    CHECK (article_id IS NOT NULL OR (scope IS NULL AND transfer_to IS NULL AND effective_on IS NULL AND excerpt IS NULL))
);
ALTER TABLE ingestion.recusal_observation ADD COLUMN IF NOT EXISTS reference_key text,
    ADD COLUMN IF NOT EXISTS text_id text, ADD COLUMN IF NOT EXISTS nor text, ADD COLUMN IF NOT EXISTS article_id text;

-- The former schema carried original document references on each observation.
-- Preserve those receipts and derive their structured identifiers from the registered URLs.
WITH existing AS (
    SELECT detail.observation_id, detail.act_number, detail.reference_url, proof.document_references,
           substring(detail.reference_url FROM '/jorf/article_jo/(JORFARTI[0-9]{12})') AS article_id,
           coalesce(substring(detail.reference_url FROM '/(?:jorf|loda)/id/(JORFTEXT[0-9]{12})'),
               (SELECT min(substring(ref FROM '/(?:jorf|loda)/id/(JORFTEXT[0-9]{12})')) FROM unnest(proof.document_references) AS ref)) AS cid,
           coalesce(substring(detail.reference_url FROM '/eli/decret/[0-9]{4}/[0-9]{1,2}/[0-9]{1,2}/([A-Z0-9-]+)/jo/texte'),
               (SELECT min(substring(ref FROM '/eli/decret/[0-9]{4}/[0-9]{1,2}/[0-9]{1,2}/([A-Z0-9-]+)/jo/texte'))
                FROM unnest(proof.document_references) AS ref)) AS eli
    FROM ingestion.recusal_observation detail JOIN ingestion.observation proof ON proof.id = detail.observation_id
    WHERE detail.reference_key IS NULL
)
UPDATE ingestion.recusal_observation detail
SET reference_key = coalesce(
        CASE WHEN existing.eli = existing.act_number THEN 'number:' || existing.eli ELSE 'nor:' || existing.eli END,
        'cid:' || existing.cid, 'reference:' || existing.reference_url),
    text_id = CASE WHEN existing.article_id IS NOT NULL THEN existing.cid END,
    article_id = existing.article_id,
    nor = CASE WHEN existing.article_id IS NOT NULL AND existing.eli <> existing.act_number THEN existing.eli END
FROM existing WHERE detail.observation_id = existing.observation_id;
ALTER TABLE ingestion.recusal_observation ALTER COLUMN reference_key SET NOT NULL;

CREATE INDEX IF NOT EXISTS recusal_by_batch ON ingestion.recusal_observation(batch_id, signed_on, act_number);

-- A receipt for an obsolete delivery does not prove that the edition was
-- published. Retain the publication itself, in the projection transaction.
CREATE TABLE knowledge.snapshot_publication (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch(id)
);
INSERT INTO knowledge.snapshot_publication
SELECT batch.id FROM knowledge.source_projection current
JOIN ingestion.batch batch USING (source, revision)
WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot';
DO $$
BEGIN
    IF to_regclass('knowledge.batch_publication') IS NOT NULL THEN
        INSERT INTO knowledge.snapshot_publication
        SELECT batch.id FROM knowledge.batch_publication previous
        JOIN ingestion.batch batch ON batch.id = previous.batch_id
        WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
        ON CONFLICT DO NOTHING;
    END IF;
END;
$$;

-- Keep an edition's membership even if a withdrawal prevents storing a proof.
CREATE TABLE ingestion.recusal_edition_member (
    batch_id uuid NOT NULL REFERENCES ingestion.batch(id),
    act_number text NOT NULL,
    signed_on date,
    reference_key text,
    text_id text,
    nor text,
    article_id text,
    PRIMARY KEY (batch_id, act_number)
);
INSERT INTO ingestion.recusal_edition_member (batch_id, act_number, signed_on, reference_key, text_id, nor, article_id)
SELECT DISTINCT ON (detail.batch_id, detail.act_number) detail.batch_id, detail.act_number,
    CASE WHEN proof.visibility = 'public' THEN detail.signed_on END,
    CASE WHEN proof.visibility = 'public' THEN detail.reference_key END,
    CASE WHEN proof.visibility = 'public' THEN detail.text_id END,
    CASE WHEN proof.visibility = 'public' THEN detail.nor END,
    CASE WHEN proof.visibility = 'public' THEN detail.article_id END
FROM ingestion.recusal_observation detail JOIN ingestion.observation proof ON proof.id = detail.observation_id
ORDER BY detail.batch_id, detail.act_number, detail.observation_id DESC;
CREATE INDEX recusal_article_reference ON ingestion.recusal_edition_member(act_number, signed_on)
WHERE article_id IS NOT NULL;

-- A new version of the same numbered measure replaces its own source's
-- earlier record. Omission does not. Select the version before applying
-- withdrawals so a revoked correction never republishes its predecessor.
CREATE VIEW read_model.recusal_record AS
WITH latest AS (
    SELECT DISTINCT ON (batch.source, member.act_number)
           batch.id, member.act_number, batch.source, batch.document_id
    FROM ingestion.recusal_edition_member member
    JOIN knowledge.snapshot_publication published ON published.batch_id = member.batch_id
    JOIN ingestion.batch batch ON batch.id = published.batch_id
    JOIN knowledge.source_projection current ON current.source = batch.source AND current.revision >= batch.revision
    ORDER BY batch.source, member.act_number, batch.revision DESC
)
SELECT detail.observation_id, latest.source, latest.document_id
FROM latest JOIN ingestion.recusal_observation detail
  ON (detail.batch_id, detail.act_number) = (latest.id, latest.act_number);

-- A historical article proves its own identifiers and their correspondence to
-- the typed act. The membership receipt keeps only this identification even
-- when the source's withdrawal prevents the article itself from being stored.
-- Withdrawal remains scoped to the source of each independently attested proof.
CREATE VIEW ingestion.recusal_reference_alias AS
SELECT detail.observation_id, 'document'::text AS scope,
       'document:' || coalesce(detail.text_id, substring(detail.reference_key FROM '^cid:(JORFTEXT[0-9]{12})$')) AS external_id
FROM ingestion.recusal_observation detail
WHERE detail.text_id IS NOT NULL OR starts_with(detail.reference_key, 'cid:')
UNION ALL
SELECT detail.observation_id, alias.scope, alias.external_id
FROM ingestion.recusal_observation detail
JOIN LATERAL (
    SELECT array_agg(DISTINCT article.article_id) AS articles, min(article.text_id) AS cid
    FROM ingestion.recusal_edition_member article
    JOIN knowledge.snapshot_publication published ON published.batch_id = article.batch_id
    WHERE (article.act_number, article.signed_on) = (detail.act_number, detail.signed_on)
      AND article.article_id IS NOT NULL
      AND detail.reference_key IN (article.reference_key, 'cid:' || article.text_id, 'nor:' || article.nor,
                                   'number:' || article.act_number)
      AND (detail.text_id IS NULL OR detail.text_id = article.text_id)
      AND (detail.nor IS NULL OR article.nor IS NULL OR detail.nor = article.nor)
    HAVING count(DISTINCT article.text_id) <= 1 AND count(DISTINCT article.nor) <= 1
) matched ON true
CROSS JOIN LATERAL (
    SELECT 'observation' AS scope, 'recusals:' || article_id AS external_id FROM unnest(matched.articles) article_id
    UNION ALL SELECT 'document', 'document:' || matched.cid WHERE matched.cid IS NOT NULL
) alias;

CREATE OR REPLACE VIEW read_model.prevention_proof AS
WITH records AS (
    SELECT * FROM read_model.recusal_record
    UNION ALL
    SELECT opinion.observation_id, batch.source, batch.document_id
    FROM ingestion.source accepted
    JOIN knowledge.source_projection published ON (published.source, published.revision) = (accepted.key, accepted.revision)
    JOIN ingestion.batch batch ON (batch.source, batch.revision) = (published.source, published.revision)
    JOIN ingestion.ethics_opinion_observation opinion ON opinion.batch_id = batch.id
    WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
)
SELECT proof.id, proof.external_id, proof.kind, proof.locator, proof.assertion_kind, proof.document_references,
       record.source, record.document_id
FROM records record
JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = record.observation_id LIMIT 1
) proof ON true
WHERE NOT EXISTS (
      SELECT FROM ingestion.observation_withdrawal_key AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.recusal_reference_alias AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id AND proof.kind = 'recusal'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS hidden ON hidden.id = linked.document_id
      WHERE linked.observation_id = proof.id
  );

-- Both the restored and empty-schema publishers expose the same typed prevention proofs.
DO $$
DECLARE definition text;
BEGIN
    definition := pg_get_functiondef('read_model.source_document_typed_proof_is_public(bigint,text)'::regprocedure);
    IF strpos(definition, 'WHEN ''recusal''') = 0 THEN
        definition := replace(definition, 'ELSE false END',
            'WHEN ''recusal'' THEN EXISTS (SELECT FROM read_model.prevention_proof WHERE id = proof_id) ELSE false END');
    END IF;
    IF strpos(definition, 'WHEN ''ethics_opinion''') = 0 THEN
        definition := replace(definition, 'ELSE false END',
            'WHEN ''ethics_opinion'' THEN EXISTS (SELECT FROM read_model.prevention_proof WHERE id = proof_id) ELSE false END');
    END IF;
    EXECUTE definition;
END;
$$;
