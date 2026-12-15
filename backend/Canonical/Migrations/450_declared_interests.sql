-- On the historical database, retain the projection trigger and the existing public proof checks.
DO $schema$
BEGIN
    IF to_regclass('ingestion.interest_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check CHECK (kind IN
            ('person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment', 'declaration', 'interest')),
        ADD CONSTRAINT interest_assertion_kind CHECK (kind <> 'interest' OR assertion_kind = 'declaration');

    CREATE OR REPLACE FUNCTION ingestion.require_current_hatvp_mapping() RETURNS trigger
    LANGUAGE plpgsql AS $$
    DECLARE
        mapping_pattern constant text := '^declarations[.]xml:v([1-9][0-9]{0,8})(?::[0-9a-f]{64})?$';
        current_mapping integer;
        incoming_mapping integer;
    BEGIN
        SELECT substring(document.version FROM mapping_pattern)::integer
        INTO current_mapping
        FROM ingestion.source AS source
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (source.key, source.revision)
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE source.key = NEW.source;

        SELECT substring(document.version FROM mapping_pattern)::integer
        INTO incoming_mapping
        FROM ingestion.document AS document WHERE document.id = NEW.document_id;

        IF current_mapping > coalesce(incoming_mapping, 0) THEN
            RAISE EXCEPTION 'Ce collecteur utilise une version antérieure du format de lecture HATVP.'
                USING ERRCODE = 'check_violation';
        END IF;
        RETURN NEW;
    END;
    $$;

    -- A previous collector would accept the same provider edition under its old format.
    CREATE TRIGGER require_current_hatvp_mapping
    BEFORE INSERT ON ingestion.batch
    FOR EACH ROW WHEN (NEW.source = 'hatvp' AND NEW.publication_scope = '' AND NEW.publication_mode = 'snapshot')
    EXECUTE FUNCTION ingestion.require_current_hatvp_mapping();

    CREATE TABLE ingestion.interest_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('interest') STORED,
        batch_id uuid NOT NULL,
        person_key text NOT NULL,
        declaration_observation_id bigint NOT NULL,
        interest_kind text NOT NULL CHECK (interest_kind IN ('direct_financial_participation')),
        issuer_name text NOT NULL CHECK (btrim(issuer_name) <> ''),
        capital_percentage numeric CHECK (capital_percentage BETWEEN 0 AND 100),
        share_count numeric CHECK (share_count BETWEEN 0 AND 79228162514264337593543950335
            AND share_count = trunc(share_count)),
        valuation_euro numeric CHECK (valuation_euro BETWEEN 0 AND 79228162514264337593543950335),
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
        FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
        FOREIGN KEY (declaration_observation_id, batch_id, person_key)
            REFERENCES ingestion.declaration_observation (observation_id, batch_id, person_key),
        UNIQUE (observation_id, declaration_observation_id)
    );

    CREATE INDEX interest_observation_batch_idx ON ingestion.interest_observation (batch_id);

    CREATE TABLE knowledge.interest (
        observation_id bigint PRIMARY KEY,
        declaration_observation_id bigint NOT NULL REFERENCES knowledge.declaration (observation_id),
        FOREIGN KEY (observation_id, declaration_observation_id)
            REFERENCES ingestion.interest_observation (observation_id, declaration_observation_id)
    );

    CREATE INDEX interest_declaration_idx ON knowledge.interest (declaration_observation_id);

    -- A worker writes declarations before advancing the source projection. Keep the
    -- interests in that transaction, including when a previous worker processes the batch.
    CREATE FUNCTION knowledge.project_declared_interests() RETURNS trigger
    LANGUAGE plpgsql AS $$
    BEGIN
        INSERT INTO knowledge.interest (observation_id, declaration_observation_id)
        SELECT interest.observation_id, filing.observation_id
        FROM ingestion.batch AS batch
        JOIN ingestion.interest_observation AS interest ON interest.batch_id = batch.id
        JOIN knowledge.declaration AS filing ON filing.observation_id = interest.declaration_observation_id
        WHERE (batch.source, batch.revision, batch.publication_scope) = (NEW.source, NEW.revision, '')
        ON CONFLICT (observation_id) DO NOTHING;

        RETURN NULL;
    END;
    $$;

    CREATE TRIGGER project_declared_interests
    AFTER INSERT OR UPDATE OF revision ON knowledge.source_projection
    FOR EACH ROW WHEN (NEW.source = 'hatvp')
    EXECUTE FUNCTION knowledge.project_declared_interests();

    CREATE OR REPLACE VIEW read_model.interest AS
    SELECT interest.observation_id, filing.person_id, detail.interest_kind, detail.issuer_name,
           detail.capital_percentage, detail.share_count, detail.valuation_euro,
           filing.source, filing.revision, filing.document_id,
           filing.provider_id, filing.provider_version, filing.filed_value, filing.filed_precision
    FROM knowledge.interest AS interest
    CROSS JOIN LATERAL (
        SELECT person_id, source, revision, document_id, provider_id, provider_version, filed_value, filed_precision
        FROM read_model.declaration
        WHERE observation_id = interest.declaration_observation_id AND source = 'hatvp'
        LIMIT 1
    ) AS filing
    JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (filing.source, filing.revision)
    JOIN ingestion.interest_observation AS detail ON detail.observation_id = interest.observation_id
    CROSS JOIN LATERAL (
        SELECT 1 FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
    ) AS evidence
    JOIN ingestion.person_observation AS declarant ON (declarant.batch_id, declarant.source_entity_id)
        = (detail.batch_id, detail.person_key)
    JOIN read_model.projected_identity AS subject ON subject.entity_id = filing.person_id
        AND subject.observation_id = declarant.observation_id
    CROSS JOIN LATERAL (
        SELECT 1 FROM ingestion.public_observation WHERE id = subject.observation_id LIMIT 1
    ) AS subject_evidence;

    CREATE OR REPLACE VIEW read_model.source_excerpt AS
    SELECT observation_id, 'declaration'::text AS kind, NULL::date AS published_on,
           NULL::text AS context_locator, NULL::text AS excerpt, filed_value AS filed_at
    FROM read_model.declaration
    UNION ALL
    SELECT observation_id, 'interest', NULL, NULL, issuer_name, filed_value
    FROM read_model.interest;

    CREATE OR REPLACE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
        SELECT CASE kind
            WHEN 'ballot' THEN EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
            WHEN 'declaration' THEN EXISTS (SELECT FROM read_model.declaration WHERE observation_id = proof_id)
            WHEN 'interest' THEN EXISTS (SELECT FROM read_model.interest WHERE observation_id = proof_id)
            ELSE false END
    $proof$;
END
$schema$;

-- The public index may be absent. A dossier is evidence only for the exact filing and a unique public URL.
CREATE FUNCTION read_model.declaration_url(provider_id text, provider_version text)
RETURNS text LANGUAGE plpgsql STABLE STRICT SET jit = off AS $url$
BEGIN
    IF to_regclass('ingestion.active_hatvp_parliament_xml_proof') IS NULL THEN
        RETURN NULL;
    END IF;
    RETURN (
        SELECT min(proof.dossier_url)
        FROM ingestion.active_hatvp_parliament_xml_proof AS proof
        WHERE (proof.declaration_id, proof.declaration_version) = (provider_id, provider_version)
        HAVING count(DISTINCT proof.dossier_url) = 1
    );
END
$url$;
