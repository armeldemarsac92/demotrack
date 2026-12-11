ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN cabinet_issuer jsonb;
ALTER TABLE ingestion.batch ADD COLUMN nominal_text_scope_complete boolean NOT NULL DEFAULT false;

ALTER TABLE ingestion.nominal_decision_observation ADD CHECK (
    cabinet_issuer IS NULL OR (
        decision_kind = 'nomination' AND effective_on IS NOT NULL AND signed_on IS NOT NULL
        AND context_excerpt IS NOT NULL AND context_locator IS NOT NULL
        AND jsonb_typeof(cabinet_issuer) = 'object'
        AND cabinet_issuer ?& ARRAY['authorityExcerpt', 'authorityLocator', 'signatureExcerpt', 'signatureLocator']
        AND jsonb_typeof(cabinet_issuer->'authorityExcerpt') = 'string'
        AND jsonb_typeof(cabinet_issuer->'authorityLocator') = 'string'
        AND jsonb_typeof(cabinet_issuer->'signatureExcerpt') = 'string'
        AND jsonb_typeof(cabinet_issuer->'signatureLocator') = 'string'
    )
);

CREATE TABLE ingestion.nominal_text_scope (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    text_id text NOT NULL CHECK (text_id ~ '^JORFTEXT[0-9]{12}$'),
    published_on date NOT NULL,
    PRIMARY KEY (batch_id, text_id)
);

-- A version file can arrive without new articles. It can supersede an issuer proof
-- without superseding the nomination clause itself.
CREATE TABLE knowledge.nominal_text_revision (
    source text NOT NULL REFERENCES ingestion.source (key),
    text_id text NOT NULL,
    edition_order timestamp without time zone NOT NULL,
    batch_id uuid NOT NULL,
    PRIMARY KEY (source, text_id),
    FOREIGN KEY (batch_id, text_id) REFERENCES ingestion.nominal_text_scope (batch_id, text_id)
);

CREATE VIEW read_model.cabinet_appointment_issuer AS
SELECT decision.observation_id, detail.cabinet_issuer
FROM read_model.nominal_decision AS decision
JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
JOIN knowledge.source_projection AS projection ON projection.source = decision.source
WHERE decision.source = 'jorf' AND detail.cabinet_issuer IS NOT NULL
  AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
  AND NOT EXISTS (
      SELECT FROM knowledge.nominal_text_revision AS current
      JOIN ingestion.batch AS edition ON edition.id = current.batch_id
      WHERE (current.source, current.text_id) = (decision.source, decision.text_id)
        AND (current.edition_order, edition.revision) > (batch.edition_order, batch.revision)
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.batch AS unchecked
      WHERE unchecked.source = decision.source AND unchecked.publication_mode = 'incremental'
        AND NOT unchecked.nominal_text_scope_complete AND unchecked.revision <= projection.revision
        AND (unchecked.edition_order, unchecked.revision) > (batch.edition_order, batch.revision)
        AND NOT EXISTS (
            SELECT FROM ingestion.batch AS verified
            WHERE verified.source = unchecked.source AND verified.publication_mode = 'incremental'
              AND verified.edition_order = unchecked.edition_order AND verified.revision <= projection.revision
              AND verified.nominal_text_scope_complete
        )
  );

-- The former graph keyed these documents by edition. Keep the keys bound to the exact
-- bytes (and, where applicable, the resource or mapping) rather than the canonical filename.
CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text, document_version text, digest text)
RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[document_key] || CASE document_source
        WHEN 'hatvp' THEN ARRAY['hatvp:' || digest || ':v2', 'hatvp:' || digest || ':v6',
                                'hatvp:' || digest || ':v7', 'hatvp:' || digest || ':v9']
        WHEN 'lobbying' THEN ARRAY['lobbying:' || digest]
        WHEN 'assemblee' THEN ARRAY['assemblee:' || digest,
                                   'assemblee:' || digest || ':mandates-v3',
                                   'assemblee:' || digest || ':mandates-v4',
                                   'assemblee:' || digest || ':mandates-v5']
        WHEN 'assemblee-archives' THEN ARRAY['assemblee-archives:' || digest || ':mandates-v1']
        WHEN 'senat' THEN ARRAY['senat:' || digest || ':mandates-v2']
        WHEN 'dila' THEN ARRAY['dila:' || digest || ':v2']
        WHEN 'assemblee-votes' THEN ARRAY['assemblee:' || digest]
        WHEN 'senat-votes' THEN ARRAY['senat:' || digest]
        WHEN 'assemblee-amendments' THEN ARRAY['assemblee-amendments:' || digest]
        WHEN 'senat-amendments' THEN ARRAY['senat-amendments:' || digest]
        WHEN 'decp' THEN ARRAY['decp:' || substring(document_version FROM
            '^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}):') || ':' || digest]
        WHEN 'entreprises' THEN ARRAY['entreprises:' || substring(document_key FROM
            '^annuaire:siren:([0-9]{9})$') || ':' || digest]
        WHEN 'recusals' THEN ARRAY['recusals:registre:' || digest]
        WHEN 'jorf' THEN ARRAY(SELECT 'jorf:' || digest || ':rules:' || version
                               FROM generate_series(7, 13) AS mapping(version) ORDER BY version)
        ELSE ARRAY[]::text[]
    END;
$$;

-- A historical "year" withdrawal targets articles from the same stock bytes in its stated years.
CREATE OR REPLACE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:(?:[1-9]|1[0-3])$') AS match(parts)
        WHERE match.parts[1] = digest
          AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                                                  AND coalesce(match.parts[3], match.parts[2])::integer
    );
$$;
