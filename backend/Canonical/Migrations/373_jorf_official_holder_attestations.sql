ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract', 'amendment', 'lobbying_exercise', 'lobbying_activity',
                        'lobbying_client', 'ethics_opinion', 'recusal', 'wikidata_claim', 'administrative_document',
                        'administrative_assertion', 'registry_unit', 'registry_mandate', 'interest',
                        'official_holder_attestation')),
    ADD CONSTRAINT official_holder_attestation_assertion_kind
        CHECK (kind <> 'official_holder_attestation' OR assertion_kind = 'official_record');

CREATE TABLE ingestion.official_holder_attestation (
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

-- The latest accepted full stock bounds both witness acceptance and existing proof visibility.
CREATE FUNCTION ingestion.jorf_holder_stock_status(
    edition_order timestamp without time zone, archive_key text, archive_url text, archive_version text, digest text
)
RETURNS text LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT CASE WHEN EXISTS (
        SELECT FROM (
            SELECT batch.edition_order, document.external_id, document.url, document.sha256
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE batch.source = 'jorf' AND batch.publication_mode = 'snapshot' AND batch.publication_scope = ''
              AND batch.coverage_start = DATE '1990-01-01' AND batch.coverage_end = batch.edition_order::date
            ORDER BY batch.revision DESC LIMIT 1
        ) AS baseline
        WHERE baseline.edition_order > $1 OR (
            baseline.edition_order = $1 AND (baseline.external_id, baseline.url, baseline.sha256) <> ($2, $3, $5)
        )
    ) THEN 'invalid-edition'
    WHEN EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('jorf', 'jorf-attributions') AND withdrawal.scope = 'document'
          AND withdrawal.external_id = ANY (
              ARRAY[$3] || ingestion.document_withdrawal_keys('jorf', $2, $4, $5)
          )
    ) THEN 'withdrawn'
    ELSE 'current' END;
$$;

-- A newer official revision or a withdrawal of either native object invalidates the combined proof.
CREATE FUNCTION ingestion.jorf_holder_attestation_is_withdrawn(
    text_id text, article_id text, edition_order timestamp without time zone,
    archive_version text, digest text, published_on date
)
RETURNS boolean LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT ingestion.jorf_nominal_proof_is_removed($1, ARRAY[$2], $3)
        OR ingestion.jorf_article_has_later_daily_update($1, $2, $3)
        OR ingestion.jorf_stock_observation_is_withdrawn($4, $5, $6)
        OR EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source IN ('jorf', 'jorf-attributions') AND withdrawal.scope = 'document'
              AND withdrawal.external_id IN ($1, $2)
        );
$$;

CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT id, batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references
FROM ingestion.observation_visible_at_source AS observation
WHERE CASE WHEN observation.batch_source = 'hatvp-mobility-opinions'
           THEN ingestion.mobility_opinion_scope_is_public(
               observation.publication_scope, observation.document_id, observation.revision, observation.observed_on)
           ELSE true END
  AND (observation.publication_scope = '' OR NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id = observation.id
  ))
  AND CASE WHEN observation.kind = 'official_holder_attestation' THEN EXISTS (
      SELECT FROM ingestion.official_holder_attestation AS attestation
      JOIN ingestion.source AS source ON source.key = 'jorf-attributions' AND source.revision = observation.revision
      JOIN ingestion.batch AS batch ON batch.id = attestation.batch_id
      JOIN ingestion.document AS edition ON edition.id = batch.document_id
      WHERE attestation.observation_id = observation.id AND attestation.batch_id = observation.batch_id
        AND observation.batch_source = source.key AND observation.publication_scope = ''
        AND batch.publication_mode = 'snapshot' AND batch.edition_order IS NOT NULL
        AND ingestion.jorf_holder_stock_status(
            batch.edition_order, edition.external_id, edition.url, edition.version, edition.sha256) = 'current'
        AND NOT ingestion.jorf_holder_attestation_is_withdrawn(
            attestation.text_id, attestation.article_id, batch.edition_order, edition.version, edition.sha256,
            observation.observed_on)
  ) ELSE true END;
