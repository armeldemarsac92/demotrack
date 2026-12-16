INSERT INTO ingestion.source (key) VALUES ('inpi') ON CONFLICT DO NOTHING;

-- Restored databases already hold these tables and restrict all documentary observations.
DO $schema$
BEGIN
    IF to_regclass('ingestion.registry_unit_observation') IS NOT NULL THEN
        RETURN;
    END IF;

    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check CHECK (kind IN (
            'person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment',
            'declaration', 'interest', 'lobbying_exercise', 'lobbying_activity', 'lobbying_client', 'public_contract',
            'registry_unit', 'registry_mandate')),
        ADD CONSTRAINT registry_restricted CHECK (visibility = 'restricted' OR kind NOT IN ('registry_unit', 'registry_mandate'));

    CREATE TABLE ingestion.registry_unit_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('registry_unit') STORED,
        siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
        denomination text NOT NULL CHECK (denomination <> ''),
        legal_form text,
        acronym text,
        creation_date date,
        dissolution_date date,
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
    );

    CREATE TABLE ingestion.registry_mandate_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('registry_mandate') STORED,
        registered_siren text NOT NULL CHECK (registered_siren ~ '^[0-9]{9}$' AND registered_siren <> '000000000'),
        holder_siren text NOT NULL CHECK (holder_siren ~ '^[0-9]{9}$' AND holder_siren <> '000000000'),
        role_code text NOT NULL CHECK (role_code <> ''),
        effective_date date,
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
    );

    CREATE TABLE ingestion.rne_scope_check (
        siren text PRIMARY KEY CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
        checked_at timestamptz NOT NULL,
        restricted boolean NOT NULL,
        provider_updated_at timestamptz,
        provider_sha256 text
    );
END
$schema$;

-- A directory restriction has neither an INPI timestamp nor a provider hash.
-- PostgreSQL checks the inserted row before executing ON CONFLICT DO UPDATE.
ALTER TABLE ingestion.rne_scope_check DROP CONSTRAINT IF EXISTS rne_scope_check_check,
    ADD CONSTRAINT rne_scope_check_check CHECK (
        (restricted OR provider_updated_at IS NOT NULL)
        AND (provider_sha256 IS NULL OR (provider_sha256 ~ '^[0-9a-f]{64}$' AND provider_updated_at IS NOT NULL))
    );

-- The directory and the RNE cannot sponsor their own lookups.
CREATE FUNCTION ingestion.rne_scope_has_evidence(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT NOT EXISTS (
        SELECT FROM read_model.legal_unit_status AS legal
        WHERE legal.siren = $1 AND legal.outcome IN ('restricted', 'outside-scope')
    ) AND (
        EXISTS (
            SELECT FROM knowledge.organization_siren AS attestation
            WHERE attestation.registry_identifiers @> ARRAY['siren:' || $1]
              AND attestation.siren = $1 AND attestation.source IN ('dila', 'lobbying')
        ) OR EXISTS (SELECT FROM read_model.search_contract_party('siren', $1))
          OR (EXISTS (SELECT FROM ingestion.bodacc_mandate_check AS sponsor WHERE sponsor.siren = $1)
              AND EXISTS (SELECT FROM ingestion.verified_bodacc_mandate AS mandate WHERE mandate.siren = $1))
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.rne_scope_is_eligible(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.rne_scope_has_evidence($1) AND NOT EXISTS (
        SELECT FROM ingestion.rne_scope_check AS checked WHERE checked.siren = $1 AND checked.restricted
    ) AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal
        WHERE source = 'inpi' AND scope = 'observation' AND external_id = 'inpi:siren:' || $1
    );
$$;

CREATE FUNCTION ingestion.rne_holder_is_eligible(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.rne_scope_is_eligible($1) AND EXISTS (
        SELECT FROM read_model.verified_legal_unit_registration AS holder WHERE holder.siren = $1
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.rne_document_is_withdrawn(registry_scope text, document_key text, document_url text,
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
            AND (withdrawal.external_id = 'inpi:' || $1 || ':' || document.sha256
                OR withdrawal.external_id = ANY(ingestion.edition_keys('inpi', document.external_id, document.version, document.sha256, document.url))
                OR EXISTS (
                    SELECT FROM ingestion.observation AS observation
                    JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
                        AND (alias.scope, alias.external_id) = (withdrawal.scope, withdrawal.external_id)
                    WHERE observation.batch_id = batch.id
                ))
        WHERE batch.source = 'inpi' AND batch.publication_scope = $1 AND EXISTS (
            SELECT FROM ingestion.registry_unit_observation AS unit
            JOIN ingestion.observation AS observed ON observed.id = unit.observation_id WHERE observed.batch_id = batch.id
        )
    );
$$;

-- Keep CADA and Wikidata on restored installations. The RNE check is identical on both schemas.
DO $review$
DECLARE
    provider text := 'NULL::bigint';
    other_sources text := 'false';
BEGIN
    IF to_regclass('ingestion.current_documentary_review') IS NOT NULL THEN
        provider := 'batch.provider_revision';
        other_sources := $other$
            batch.source = 'cada' OR EXISTS (
                SELECT FROM ingestion.wikidata_claim_observation AS claim
                WHERE claim.observation_id = observation.id AND
                    ingestion.wikidata_biography_is_public('biographies:person:' || claim.biography_id, claim.biography_url)
            )
        $other$;
    END IF;

    EXECUTE format($view$
    CREATE OR REPLACE VIEW ingestion.current_documentary_review AS
    SELECT observation.id, batch.source, batch.publication_scope, batch.revision, observation.kind,
           observation.external_id, observation.source_record_id, observation.locator,
           observation.assertion_kind, observation.observed_on, %s AS provider_revision,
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
    WHERE batch.source IN ('inpi', 'wikidata', 'cada')
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawn WHERE withdrawn.source = batch.source
            AND ((withdrawn.scope = 'document' AND withdrawn.external_id IN (document.external_id, document.url, accepted.scope))
              OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (observation.external_id, observation.source_record_id)))
      ) AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key AS alias
          JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
              (batch.source, alias.scope, alias.external_id)
          WHERE alias.observation_id = observation.id
      ) AND CASE WHEN batch.source = 'inpi' THEN ingestion.rne_scope_is_eligible(batch.publication_scope)
          AND NOT ingestion.rne_document_is_withdrawn(batch.publication_scope, document.external_id, document.url,
              document.sha256, document.provider_updated_at)
          AND (observation.kind <> 'registry_mandate' OR EXISTS (
              SELECT FROM ingestion.registry_mandate_observation AS mandate
              WHERE mandate.observation_id = observation.id AND ingestion.rne_holder_is_eligible(mandate.holder_siren)
          ))
          ELSE (%s) END
    $view$, provider, other_sources);
END
$review$;

-- A private capture can be rebuilt without changing its visibility.
CREATE OR REPLACE VIEW knowledge.maintained_batch AS
SELECT batch.id, current.source, current.scope, current.revision
FROM knowledge.published_revision AS current
JOIN ingestion.batch AS batch USING (source, revision)
WHERE current.visible OR EXISTS (
    SELECT FROM ingestion.legal_unit_observation AS unit WHERE unit.batch_id = batch.id)
    OR (current.source IN ('decp', 'inpi') AND EXISTS (
        SELECT FROM ingestion.source_scope AS accepted
        WHERE (accepted.source, accepted.scope, accepted.revision)
            = (current.source, current.scope, current.revision)));
