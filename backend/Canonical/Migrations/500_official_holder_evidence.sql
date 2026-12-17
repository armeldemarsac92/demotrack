-- All attestations before this migration came from the official journal.
-- No subsequent producer inherits its identifier namespace.
ALTER TABLE ingestion.official_holder_attestation
    ADD COLUMN identifier_authority text NOT NULL DEFAULT 'jorf' CHECK (btrim(identifier_authority) <> ''),
    DROP CONSTRAINT official_holder_attestation_text_id_check,
    DROP CONSTRAINT official_holder_attestation_article_id_check,
    DROP CONSTRAINT official_holder_attestation_batch_id_text_id_article_id_key,
    ADD CHECK (btrim(text_id) <> ''),
    ADD CHECK (btrim(article_id) <> ''),
    ADD UNIQUE (batch_id, identifier_authority, text_id, article_id);
ALTER TABLE ingestion.official_holder_attestation ALTER COLUMN identifier_authority DROP DEFAULT;

-- JORF adapter. Both imports refer to the same physical archive. Only that
-- archive contributes these extra restrictions, including on historical keys.
CREATE VIEW ingestion.holder_document_restriction AS
SELECT p.observation_id
FROM ingestion.official_holder_attestation p
JOIN ingestion.observation o ON o.id = p.observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
JOIN ingestion.document d ON d.id = b.document_id
WHERE (b.source = 'jorf-attributions' OR p.identifier_authority = 'jorf') AND (
    b.source <> 'jorf-attributions' OR p.identifier_authority <> 'jorf'
    OR b.coverage_start IS DISTINCT FROM DATE '1990-01-01'
    OR b.edition_order IS NULL OR b.coverage_end IS DISTINCT FROM b.edition_order::date
    OR ingestion.holder_archive_withdrawn(d.external_id, d.url, d.version, d.sha256)
    OR EXISTS (
        SELECT FROM ingestion.withdrawal w
        WHERE w.source IN ('jorf', 'jorf-attributions') AND w.scope = 'document'
          AND (w.external_id IN (p.article_id, p.text_id)
               OR ingestion.jorf_stock_withdrawal_applies(w.external_id, d.version, d.sha256, o.observed_on))
    )
    OR EXISTS (
        SELECT FROM ingestion.jorf_removed_nominal_object r JOIN ingestion.batch n ON n.id = r.batch_id
        WHERE r.object_id IN (p.article_id, p.text_id) AND n.source = 'jorf' AND n.edition_order >= b.edition_order
    )
    OR EXISTS (
        -- The journal assigns globally unique article IDs, even across texts.
        SELECT FROM ingestion.official_holder_attestation a JOIN ingestion.batch n ON n.id = a.batch_id
        WHERE a.article_id = p.article_id AND a.text_id <> p.text_id AND a.identifier_authority = p.identifier_authority
          AND n.source = b.source AND n.edition_order > b.edition_order
    )
    OR EXISTS (
        SELECT FROM ingestion.nominal_article_scope a JOIN ingestion.batch n ON n.id = a.batch_id
        WHERE a.article_id = p.article_id AND n.source = 'jorf' AND n.publication_mode <> 'stock_articles'
          AND n.edition_order > b.edition_order AND (
              a.text_id <> p.text_id OR a.published_on <> o.observed_on
              OR n.publication_mode = 'incremental' AND a.citations IS NULL
              OR a.opening_hash <> sha256(convert_to(regexp_replace(p.article_excerpt, '[[:space:]  ]+', ' ', 'g'), 'UTF8'))
              OR a.opening_hash IS NULL AND cardinality(a.citations) > 0 AND NOT ingestion.cites_passage(
                  a.citations, a.citations_ordered, p.title, regexp_replace(p.article_excerpt, '[[:space:]  ]+', ' ', 'g')))
    )
    OR EXISTS (
        SELECT FROM ingestion.nominal_text_scope t JOIN ingestion.batch n ON n.id = t.batch_id
        WHERE t.text_id = p.text_id AND n.source = 'jorf' AND n.edition_order > b.edition_order
          AND (t.published_on <> o.observed_on OR t.signed_on <> p.signed_on
               OR t.title_hash <> sha256(convert_to(p.title, 'UTF8'))
               OR n.publication_mode = 'incremental' AND t.title_hash IS NULL)
    )
);

-- A producer can correct only its own dated statements. The publication
-- date orders editions without a finer timestamp, never their arrival time.
CREATE OR REPLACE VIEW ingestion.holder_evidence AS
WITH editions AS NOT MATERIALIZED (
    SELECT p.*, b.source, coalesce(b.edition_order, d.published_on::timestamp) AS edition
    FROM ingestion.official_holder_attestation p
    JOIN ingestion.batch b ON b.id = p.batch_id
    JOIN ingestion.document d ON d.id = b.document_id
)
SELECT p.observation_id, p.batch_id, p.text_id, p.article_id, p.normalized_name, p.authority_role, p.signed_on,
       p.article_excerpt, p.signature_excerpt, p.signature_locator, p.structure_locator, p.title, valid.citations,
       p.identifier_authority
FROM editions p
CROSS JOIN LATERAL (
    SELECT jsonb_agg(citation ORDER BY ordinal) AS citations
    FROM jsonb_array_elements(p.citations) WITH ORDINALITY AS cited(citation, ordinal)
    WHERE NOT EXISTS (
        SELECT FROM editions newer
        WHERE (newer.source, newer.identifier_authority, newer.text_id, newer.article_id)
            = (p.source, p.identifier_authority, p.text_id, p.article_id)
          AND newer.edition > p.edition
          AND ((newer.normalized_name, newer.authority_role, newer.signed_on)
                  <> (p.normalized_name, p.authority_role, p.signed_on)
               OR EXISTS (
                   SELECT FROM jsonb_array_elements(newer.citations) corrected
                   WHERE corrected->>'textId' = citation->>'textId'
                     AND corrected->>'signedAt' <> citation->>'signedAt'))
    )
) valid
WHERE valid.citations IS NOT NULL;

-- public_observation checks access, linked documents and withdrawal keys.
-- Independent scopes coexist with the last historical unscoped snapshot.
CREATE OR REPLACE FUNCTION ingestion.holder_available(proof_id bigint, published date)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.holder_evidence p
        JOIN ingestion.batch b ON b.id = p.batch_id
        WHERE p.observation_id = proof_id
          AND (b.publication_mode = 'overlapping' OR b.publication_mode = 'snapshot' AND b.publication_scope = ''
              AND b.revision = (SELECT max(revision) FROM ingestion.batch
                                WHERE source = b.source AND publication_scope = ''))
          AND NOT EXISTS (SELECT FROM ingestion.holder_document_restriction r WHERE r.observation_id = proof_id)
    );
$$;
