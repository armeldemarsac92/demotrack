ALTER TABLE ingestion.batch ADD COLUMN publication_mode text NOT NULL DEFAULT 'snapshot'
    CHECK (publication_mode IN ('snapshot', 'incremental')),
    ADD COLUMN edition_order timestamp without time zone,
    ADD CHECK (publication_mode <> 'incremental' OR edition_order IS NOT NULL);

-- Stock batches accepted before edition_order was stored still have the validated filename.
WITH dated AS (
    SELECT batch.id, split_part(replace(document.external_id, 'Freemium_jorf_global_', ''), '.tar.gz', 1) AS stamp
    FROM ingestion.batch AS batch
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE batch.source = 'jorf'
      AND document.external_id ~ '^Freemium_jorf_global_[0-9]{8}-[0-9]{6}\.tar\.gz$'
)
UPDATE ingestion.batch AS batch
SET edition_order = make_timestamp(substring(stamp, 1, 4)::integer, substring(stamp, 5, 2)::integer,
    substring(stamp, 7, 2)::integer, substring(stamp, 10, 2)::integer,
    substring(stamp, 12, 2)::integer, substring(stamp, 14, 2)::double precision)
FROM dated
WHERE batch.id = dated.id;

CREATE INDEX batch_mode_revision_idx ON ingestion.batch (source, publication_mode, revision DESC);
CREATE UNIQUE INDEX batch_incremental_edition_idx ON ingestion.batch (source, edition_order)
    WHERE publication_mode = 'incremental';
CREATE INDEX projected_nominal_decision_article_scope_idx
    ON read_model.projected_nominal_decision (source, text_id, article_id);

CREATE TABLE ingestion.nominal_article_scope (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    text_id text NOT NULL CHECK (text_id ~ '^JORFTEXT[0-9]{12}$'),
    article_id text NOT NULL CHECK (article_id ~ '^JORFARTI[0-9]{12}$'),
    PRIMARY KEY (batch_id, text_id, article_id)
);

CREATE TABLE knowledge.nominal_article_revision (
    source text NOT NULL REFERENCES ingestion.source (key),
    text_id text NOT NULL,
    article_id text NOT NULL,
    edition_order timestamp without time zone NOT NULL,
    batch_id uuid NOT NULL,
    PRIMARY KEY (source, text_id, article_id),
    FOREIGN KEY (batch_id, text_id, article_id)
        REFERENCES ingestion.nominal_article_scope (batch_id, text_id, article_id)
);
