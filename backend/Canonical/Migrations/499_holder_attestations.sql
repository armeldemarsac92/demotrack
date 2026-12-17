-- A signed witness is independent of the two decisions it may corroborate.
DO $$
DECLARE
    allowed text;
BEGIN
    IF to_regclass('ingestion.official_holder_attestation') IS NULL THEN
        SELECT pg_get_expr(conbin, conrelid) INTO STRICT allowed
        FROM pg_constraint WHERE conrelid = 'ingestion.observation'::regclass
          AND conname = 'observation_kind_check';
        ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
            ADD CONSTRAINT official_holder_attestation_assertion_kind
                CHECK (kind <> 'official_holder_attestation' OR assertion_kind = 'official_record');
        EXECUTE format('ALTER TABLE ingestion.observation ADD CONSTRAINT observation_kind_check CHECK ((%s) OR kind = %L)',
                       allowed, 'official_holder_attestation');
    END IF;
END;
$$;

CREATE TABLE IF NOT EXISTS ingestion.official_holder_attestation (
    observation_id bigint PRIMARY KEY,
    batch_id uuid NOT NULL,
    text_id text NOT NULL CHECK (text_id ~ '^JORFTEXT[0-9]{12}$'),
    article_id text NOT NULL CHECK (article_id ~ '^JORFARTI[0-9]{12}$'),
    normalized_name text NOT NULL CHECK (btrim(normalized_name) <> ''),
    authority_role text NOT NULL CHECK (btrim(authority_role) <> ''),
    signed_on date NOT NULL,
    article_excerpt text NOT NULL CHECK (btrim(article_excerpt) <> ''),
    signature_excerpt text NOT NULL CHECK (btrim(signature_excerpt) <> ''),
    signature_locator text NOT NULL CHECK (btrim(signature_locator) <> ''),
    structure_locator text NOT NULL CHECK (btrim(structure_locator) <> ''),
    citations jsonb NOT NULL CHECK (jsonb_typeof(citations) = 'array' AND citations <> '[]'::jsonb),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE,
    UNIQUE (batch_id, text_id, article_id)
);
ALTER TABLE ingestion.official_holder_attestation ADD COLUMN title text;
-- Legacy witnesses kept the first passage but not its title. Check the
-- opening independently of the title-prefixed hashes of the daily edition.
ALTER TABLE ingestion.nominal_article_scope ADD COLUMN opening_hash bytea;
CREATE INDEX holder_article ON ingestion.official_holder_attestation(article_id);

-- A corrected date invalidates that reference only. Keep the cited order
-- and all other independently attested references, including omitted ones.
CREATE VIEW ingestion.holder_evidence AS
SELECT p.observation_id, p.batch_id, p.text_id, p.article_id, p.normalized_name, p.authority_role, p.signed_on,
       p.article_excerpt, p.signature_excerpt, p.signature_locator, p.structure_locator, p.title, valid.citations
FROM ingestion.official_holder_attestation p
JOIN ingestion.batch b ON b.id = p.batch_id
CROSS JOIN LATERAL (
    SELECT jsonb_agg(citation ORDER BY ordinal) AS citations
    FROM jsonb_array_elements(p.citations) WITH ORDINALITY AS cited(citation, ordinal)
    WHERE NOT EXISTS (
        SELECT FROM ingestion.official_holder_attestation a JOIN ingestion.batch n ON n.id = a.batch_id
        CROSS JOIN LATERAL jsonb_array_elements(a.citations) corrected
        WHERE a.article_id = p.article_id AND n.edition_order > b.edition_order
          AND corrected->>'textId' = citation->>'textId' AND corrected->>'signedAt' <> citation->>'signedAt'
    )
) valid
WHERE valid.citations IS NOT NULL;

CREATE FUNCTION ingestion.holder_archive_withdrawn(ref text, url text, version text, digest text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal w
        WHERE w.source IN ('jorf', 'jorf-attributions') AND w.scope = 'document'
          AND w.external_id = ANY(ingestion.edition_keys('jorf', ref, version, digest, url)
              || ingestion.edition_keys('jorf-attributions', ref, version, digest, url)
              || ARRAY['jorf:' || digest || ':year:' || split_part(version, ':', 4),
                       'jorf:' || digest || ':year:' || split_part(version, ':', 4) || ':rules:' || split_part(version, ':', 2)])
    );
$$;

-- An omitted witness leaves the previous support intact. A withdrawal, a
-- conflicting signed witness or a corrected, cited passage invalidates it.
CREATE FUNCTION ingestion.holder_available(proof_id bigint, published date)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.holder_evidence p
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.document d ON d.id = b.document_id
        WHERE p.observation_id = proof_id AND b.source = 'jorf-attributions'
          AND b.coverage_start = DATE '1990-01-01' AND b.coverage_end = b.edition_order::date
          AND (b.publication_mode = 'overlapping' OR b.publication_mode = 'snapshot' AND b.publication_scope = ''
              AND b.revision = (SELECT max(revision) FROM ingestion.batch
                                WHERE source = b.source AND publication_scope = ''))
          AND NOT ingestion.holder_archive_withdrawn(d.external_id, d.url, d.version, d.sha256)
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal w
              WHERE w.source IN ('jorf', 'jorf-attributions') AND w.scope = 'document'
                AND (w.external_id IN (p.article_id, p.text_id)
                     OR ingestion.jorf_stock_withdrawal_applies(w.external_id, d.version, d.sha256, published))
          )
          AND NOT EXISTS (
              SELECT FROM ingestion.jorf_removed_nominal_object r JOIN ingestion.batch n ON n.id = r.batch_id
              WHERE r.object_id IN (p.article_id, p.text_id) AND n.source = 'jorf' AND n.edition_order >= b.edition_order
          )
          AND NOT EXISTS (
              SELECT FROM ingestion.official_holder_attestation a JOIN ingestion.batch n ON n.id = a.batch_id
              WHERE a.article_id = p.article_id AND n.edition_order > b.edition_order
                AND (a.text_id, a.signed_on, a.normalized_name, a.authority_role) <>
                    (p.text_id, p.signed_on, p.normalized_name, p.authority_role)
          )
          AND NOT EXISTS (
              SELECT FROM ingestion.nominal_article_scope a JOIN ingestion.batch n ON n.id = a.batch_id
              WHERE a.article_id = p.article_id AND n.source = 'jorf' AND n.publication_mode <> 'stock_articles'
                AND n.edition_order > b.edition_order AND (
                    a.text_id <> p.text_id OR a.published_on <> published
                    OR n.publication_mode = 'incremental' AND a.citations IS NULL
                    OR a.opening_hash <> sha256(convert_to(regexp_replace(p.article_excerpt, '[[:space:]  ]+', ' ', 'g'), 'UTF8'))
                    OR a.opening_hash IS NULL AND cardinality(a.citations) > 0 AND NOT ingestion.cites_passage(
                        a.citations, a.citations_ordered, p.title, regexp_replace(p.article_excerpt, '[[:space:]  ]+', ' ', 'g')))
          )
          AND NOT EXISTS (
              SELECT FROM ingestion.nominal_text_scope t JOIN ingestion.batch n ON n.id = t.batch_id
              WHERE t.text_id = p.text_id AND n.source = 'jorf' AND n.edition_order > b.edition_order
                AND (t.published_on <> published OR t.signed_on <> p.signed_on
                     OR t.title_hash <> sha256(convert_to(p.title, 'UTF8'))
                     OR n.publication_mode = 'incremental' AND t.title_hash IS NULL)
          )
    );
$$;

DO $migration$
DECLARE
    historical text;
BEGIN
    IF to_regclass('ingestion.observation_visible_at_source') IS NOT NULL THEN
        -- The restored schema also protects private opinions, linked documents,
        -- hearing locators and reviewed declarations. Remove only its former
        -- requirement that a witness belong to the latest global snapshot.
        CREATE OR REPLACE VIEW ingestion.public_observation AS
        SELECT * FROM (
            SELECT id, batch_id, external_id, source_record_id, kind,
                   CASE WHEN EXISTS (
                       SELECT FROM ingestion.senate_hearing_collection c
                       WHERE c.batch_id = o.batch_id AND c.mode = 'catalogue'
                   ) OR EXISTS (
                       SELECT FROM knowledge.document_analysis_binding b
                       WHERE b.admitted_batch_id = o.batch_id AND b.document_version LIKE 'senate-hearing-affiliations-v3:%'
                       OFFSET 0
                   ) THEN ingestion.hearing_locator(o.batch_id, o.id, o.kind)
                   ELSE locator END AS locator,
                   assertion_kind, visibility, observed_on, document_references
            FROM ingestion.observation_visible_at_source o
            WHERE CASE WHEN o.batch_source = 'hatvp-mobility-opinions' THEN
                ingestion.mobility_opinion_scope_is_public(o.publication_scope, o.document_id, o.revision, o.observed_on)
                ELSE true END
              AND (o.publication_scope = '' OR NOT EXISTS (
                  SELECT FROM ingestion.observation_document linked
                  JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                  WHERE linked.observation_id = o.id))
        ) supported WHERE locator IS NOT NULL
            AND (kind <> 'position' OR id NOT IN (SELECT * FROM knowledge.hidden_declaration_positions()));

        -- Keep the published historical proof when the first independent scope arrives.
        historical := pg_get_functiondef('knowledge.official_holder_attestation_match(bigint)'::regprocedure);
        historical := replace(historical, 'FROM ingestion.official_holder_attestation AS holder',
                                          'FROM ingestion.holder_evidence AS holder');
        EXECUTE replace(historical,
            'JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)', '');
    END IF;

    EXECUTE format($view$
        CREATE OR REPLACE VIEW ingestion.public_observation AS
        SELECT evidence.* FROM (%s) evidence
        WHERE CASE WHEN evidence.kind = 'official_holder_attestation' THEN
            ingestion.holder_available(evidence.id, evidence.observed_on) ELSE true END
    $view$, rtrim(pg_get_viewdef('ingestion.public_observation'::regclass), E'; \n'));
END;
$migration$;

DROP FUNCTION IF EXISTS ingestion.jorf_holder_stock_status(timestamp, text, text, text, text);
DROP FUNCTION IF EXISTS ingestion.jorf_holder_attestation_is_withdrawn(text, text, timestamp, text, text, date);
