CREATE TABLE ingestion.rne_scope_check (
    siren text PRIMARY KEY CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    checked_at timestamptz NOT NULL,
    restricted boolean NOT NULL,
    provider_updated_at timestamptz,
    provider_sha256 text CHECK (provider_sha256 ~ '^[0-9a-f]{64}$' AND provider_updated_at IS NOT NULL)
);

-- Earlier RNE documents have a projection hash only. Capture the provider hash on the next verified read.
INSERT INTO ingestion.rne_scope_check (siren, checked_at, restricted, provider_updated_at)
SELECT accepted.scope, document.collected_at, false, document.provider_updated_at
FROM ingestion.source_scope AS accepted
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE accepted.source = 'inpi' AND document.provider_updated_at IS NOT NULL;

CREATE OR REPLACE FUNCTION ingestion.rne_scope_is_eligible(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT NOT EXISTS (
        SELECT FROM read_model.legal_unit_status AS legal
        WHERE legal.siren = $1 AND legal.outcome IN ('restricted', 'outside-scope')
    ) AND (
        EXISTS (
            SELECT FROM ingestion.organization_observation AS organization
            JOIN ingestion.batch AS batch ON batch.id = organization.batch_id AND batch.source IN ('dila', 'lobbying')
            JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
            JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (batch.source, batch.revision)
            JOIN read_model.identity AS identity ON (identity.observation_id, identity.source, identity.revision)
                = (organization.observation_id, batch.source, batch.revision)
            JOIN ingestion.public_observation AS proof ON proof.id = organization.observation_id
            WHERE organization.registry_identifiers @> ARRAY['siren:' || $1]
              AND proof.assertion_kind IN ('official_record', 'declaration')
        ) OR EXISTS (SELECT FROM read_model.search_contract_party('siren', $1))
          OR EXISTS (SELECT FROM read_model.bodacc_mandate AS mandate WHERE mandate.siren = $1)
    );
$$;

CREATE FUNCTION ingestion.rne_document_is_withdrawn(registry_scope text, document_key text, document_url text,
    projection_sha256 text, updated_at timestamptz) RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = 'inpi' AND withdrawal.scope = 'document'
          AND withdrawal.external_id IN ($1, $2, $3, 'inpi:' || $1 || ':' || $4)
    ) OR EXISTS (
        -- Earlier rights-filtered projections had their own hash for the same provider edition.
        SELECT FROM ingestion.batch AS batch
        JOIN ingestion.document AS document ON document.id = batch.document_id AND document.provider_updated_at = $5
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source AND withdrawal.scope = 'document'
            AND (withdrawal.external_id = 'inpi:' || $1 || ':' || document.sha256 OR EXISTS (
                SELECT FROM ingestion.observation AS observation
                JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
                    AND (alias.scope, alias.external_id) = (withdrawal.scope, withdrawal.external_id)
                WHERE observation.batch_id = batch.id
            ))
        WHERE batch.source = 'inpi' AND batch.publication_scope = $1 AND batch.received > 0
    );
$$;

CREATE OR REPLACE VIEW ingestion.current_documentary_review AS
SELECT observation.id, batch.source, batch.publication_scope, batch.revision, observation.kind,
       observation.external_id, observation.source_record_id, observation.locator,
       observation.assertion_kind, observation.observed_on, batch.provider_revision,
       document.external_id AS document_key, document.title AS document, document.producer,
       document.url, document.license,
       CASE WHEN batch.source = 'inpi' THEN split_part(document.version, ':capture:', 1) ELSE document.version END AS version,
       document.sha256, document.collected_at, document.published_on
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS projected USING (source, scope, revision)
JOIN ingestion.batch AS batch
    ON (batch.source, batch.publication_scope, batch.revision) = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.visibility = 'restricted'
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE batch.source IN ('wikidata', 'cada', 'inpi')
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawn WHERE withdrawn.source = batch.source
        AND ((withdrawn.scope = 'document' AND withdrawn.external_id IN (document.external_id, document.url, accepted.scope))
          OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (observation.external_id, observation.source_record_id)))
  ) AND NOT EXISTS (
      SELECT FROM ingestion.observation_withdrawal_key AS alias
      JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
          (batch.source, alias.scope, alias.external_id)
      WHERE alias.observation_id = observation.id
  ) AND CASE batch.source
      WHEN 'wikidata' THEN EXISTS (
          SELECT FROM ingestion.wikidata_claim_observation AS claim
          WHERE claim.observation_id = observation.id AND
            ingestion.wikidata_biography_is_public('biographies:person:' || claim.biography_id, claim.biography_url)
      )
      WHEN 'inpi' THEN ingestion.rne_scope_is_eligible(batch.publication_scope)
          AND NOT ingestion.rne_document_is_withdrawn(batch.publication_scope, document.external_id, document.url,
              document.sha256, document.provider_updated_at)
          AND (observation.kind <> 'registry_mandate' OR EXISTS (
              SELECT FROM ingestion.registry_mandate_observation AS mandate
              JOIN read_model.legal_unit AS holder ON holder.siren = mandate.holder_siren
              WHERE mandate.observation_id = observation.id AND ingestion.rne_scope_is_eligible(holder.siren)
          ))
      ELSE true END;
