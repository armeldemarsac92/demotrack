-- The advanced schema already has the catalogue, bindings and withdrawal handlers.
DO $migration$
BEGIN
    IF to_regclass('knowledge.document_analysis_binding') IS NOT NULL THEN
        RETURN;
    END IF;

    ALTER TABLE ingestion.batch
        ADD COLUMN publication_mode text NOT NULL DEFAULT 'snapshot'
            CHECK (publication_mode IN ('snapshot', 'incremental')),
        ADD COLUMN edition_order timestamp without time zone,
        ADD CHECK (publication_mode <> 'incremental' OR edition_order IS NOT NULL),
        ADD COLUMN publication_scope text NOT NULL DEFAULT '',
        ADD UNIQUE (source, publication_scope, revision);

    CREATE TABLE ingestion.source_scope (
        source text NOT NULL REFERENCES ingestion.source (key),
        scope text NOT NULL CHECK (scope <> ''),
        revision bigint NOT NULL CHECK (revision > 0),
        PRIMARY KEY (source, scope),
        FOREIGN KEY (source, scope, revision) REFERENCES ingestion.batch (source, publication_scope, revision)
    );

    CREATE TABLE knowledge.scope_projection (
        source text NOT NULL,
        scope text NOT NULL,
        revision bigint NOT NULL CHECK (revision > 0),
        PRIMARY KEY (source, scope),
        FOREIGN KEY (source, scope) REFERENCES ingestion.source_scope (source, scope),
        FOREIGN KEY (source, scope, revision) REFERENCES ingestion.batch (source, publication_scope, revision)
    );

    CREATE TABLE ingestion.observation_withdrawal_key (
        observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
        scope text NOT NULL CHECK (scope IN ('document', 'observation')),
        external_id text NOT NULL CHECK (external_id <> ''),
        PRIMARY KEY (observation_id, scope, external_id)
    );

    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check
            CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'ethics_opinion'));

    CREATE TABLE ingestion.ethics_opinion_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('ethics_opinion') STORED,
        batch_id uuid NOT NULL,
        opinion_number text NOT NULL CHECK (opinion_number <> ''),
        opinion_on date NOT NULL,
        category text NOT NULL CHECK (category <> ''),
        outcome text,
        reference_url text NOT NULL CHECK (reference_url <> ''),
        normalized_subject_name text,
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
        FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE
    );

    CREATE VIEW read_model.prevention_proof AS
    SELECT proof.id, proof.external_id, proof.kind, proof.locator, proof.assertion_kind, proof.document_references,
           batch.source, batch.document_id
    FROM ingestion.source AS accepted
    JOIN knowledge.source_projection AS published
        ON (published.source, published.revision) = (accepted.key, accepted.revision)
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
    JOIN ingestion.public_observation AS proof ON proof.batch_id = batch.id
    WHERE batch.source = 'ethics' AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
      AND proof.kind = 'ethics_opinion'
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key AS alias
          JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
              AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
          WHERE alias.observation_id = proof.id
      );

    CREATE TABLE knowledge.document_analysis_binding (
        attempt_id uuid NOT NULL REFERENCES knowledge.document_analysis_attempt (id),
        catalogue_observation_id bigint NOT NULL REFERENCES ingestion.ethics_opinion_observation (observation_id),
        kind text NOT NULL CHECK (kind <> ''),
        request_key text NOT NULL CHECK (request_key <> ''),
        input_revision bigint NOT NULL CHECK (input_revision > 0),
        documentary_generation bigint NOT NULL CHECK (documentary_generation >= 0),
        document_sha256 text NOT NULL CHECK (document_sha256 ~ '^[0-9a-f]{64}$'),
        document_version text NOT NULL CHECK (document_version <> ''),
        bound_at timestamptz NOT NULL DEFAULT clock_timestamp(),
        admitted_batch_id uuid REFERENCES ingestion.batch (id),
        admitted_at timestamptz,
        withdrawn_at timestamptz,
        proposal_batch_id uuid REFERENCES ingestion.batch (id),
        PRIMARY KEY (attempt_id, catalogue_observation_id, kind, request_key, input_revision,
                     documentary_generation, document_sha256, document_version),
        CHECK ((admitted_batch_id IS NULL) = (admitted_at IS NULL))
    );

    CREATE UNIQUE INDEX document_analysis_single_admission
        ON knowledge.document_analysis_binding (catalogue_observation_id, kind, request_key, documentary_generation,
                                               document_sha256, document_version)
        WHERE admitted_batch_id IS NOT NULL;

    CREATE INDEX document_analysis_binding_request
        ON knowledge.document_analysis_binding (kind, request_key, input_revision, documentary_generation)
        WHERE withdrawn_at IS NULL;

    -- For the catalogue and mobility documents, the registered key is the document key.
    CREATE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text,
        document_version text, digest text) RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
        SELECT ARRAY[document_key];
    $$;

    CREATE FUNCTION knowledge.hatvp_analysis_withdrawal_matches(opinion_id bigint, request_key text,
        document_version text, digest text, withdrawn_source text, withdrawn_scope text, withdrawn_key text)
    RETURNS boolean LANGUAGE sql STABLE AS $$
        SELECT CASE withdrawn_source
        WHEN 'hatvp-mobility-opinions' THEN (
            (withdrawn_scope = 'observation' AND (withdrawn_key = request_key OR
                withdrawn_key = withdrawn_source || ':' || request_key OR
                starts_with(withdrawn_key, withdrawn_source || ':' || request_key || ':')))
            OR (withdrawn_scope = 'document' AND withdrawn_key = ANY (
                ingestion.document_withdrawal_keys(withdrawn_source, withdrawn_source || ':' || request_key,
                    document_version, digest) || ARRAY[request_key, (SELECT reference_url
                        FROM ingestion.ethics_opinion_observation WHERE observation_id = opinion_id)]))
            OR EXISTS (
                SELECT FROM ingestion.batch AS batch
                JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
                LEFT JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
                WHERE (batch.source, batch.publication_scope) = (withdrawn_source, request_key)
                  AND ((withdrawn_scope = 'observation' AND withdrawn_key IN (observed.external_id, observed.source_record_id))
                      OR (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key))
            ))
        WHEN 'ethics' THEN EXISTS (
            SELECT FROM ingestion.observation AS observed
            JOIN ingestion.batch AS batch ON batch.id = observed.batch_id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            LEFT JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
            WHERE observed.id = opinion_id
              AND ((withdrawn_scope = 'observation' AND withdrawn_key IN (observed.external_id, observed.source_record_id))
                  OR (withdrawn_scope = 'document' AND withdrawn_key = ANY (
                      ingestion.document_withdrawal_keys(withdrawn_source, document.external_id, document.version, document.sha256)))
                  OR (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key)))
        ELSE false END;
    $$;

    CREATE FUNCTION knowledge.hatvp_analysis_proposal_withdrawal_key(withdrawn_source text,
        withdrawn_scope text, withdrawn_key text) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
        SELECT withdrawn_source = 'hatvp-mobility-opinions' AND (
            (withdrawn_scope = 'document' AND withdrawn_key NOT LIKE '%://%'
                AND withdrawn_key ~ '^.+:responses:[0-9a-f]{32}$')
            OR (withdrawn_scope = 'observation'
                AND withdrawn_key ~ '^hatvp-mobility-opinions:.+:responses:[0-9a-f]{32}(:|$)')
        );
    $$;

END;
$migration$;

-- Both schemas must honour the observation's own keys, including aliases private to this attempt.
CREATE OR REPLACE FUNCTION knowledge.hatvp_analysis_binding_withdrawal_matches(opinion_id bigint, request_key text,
    document_version text, digest text, attempt_id uuid, withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT CASE
        WHEN attempt_id IS NOT NULL AND withdrawn_source = 'hatvp-mobility-opinions' AND (
            (withdrawn_scope = 'document' AND withdrawn_key = ANY (
                ingestion.document_withdrawal_keys(withdrawn_source, proposal.document_key, document_version, digest)
                || ARRAY[proposal.scope]))
            OR (withdrawn_scope = 'observation' AND (
                withdrawn_key = proposal.document_key OR starts_with(withdrawn_key, proposal.document_key || ':')))
            OR EXISTS (
                SELECT FROM ingestion.batch AS capture
                JOIN ingestion.observation AS observed ON observed.batch_id = capture.id
                LEFT JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
                WHERE (capture.source, capture.publication_scope) = (withdrawn_source, proposal.scope)
                  AND ((withdrawn_scope = 'observation' AND withdrawn_key IN (observed.external_id, observed.source_record_id))
                      OR (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key))
            )
        ) THEN true
        WHEN knowledge.hatvp_analysis_proposal_withdrawal_key(withdrawn_source, withdrawn_scope, withdrawn_key) THEN false
        ELSE knowledge.hatvp_analysis_withdrawal_matches(opinion_id, request_key, document_version, digest,
            withdrawn_source, withdrawn_scope, withdrawn_key)
    END
    FROM (SELECT request_key || ':responses:' || replace(attempt_id::text, '-', '') AS scope) AS scoped
    CROSS JOIN LATERAL (SELECT scoped.scope, withdrawn_source || ':' || scoped.scope AS document_key) AS proposal;
$$;

DO $migration$
BEGIN
    IF to_regprocedure('knowledge.hatvp_analysis_withdrawn(bigint,text,text,text,uuid)') IS NOT NULL THEN
        RETURN;
    END IF;

    CREATE FUNCTION knowledge.hatvp_analysis_withdrawn(opinion_id bigint, request_key text, document_version text,
        digest text, attempt_id uuid) RETURNS boolean LANGUAGE sql STABLE AS $$
        SELECT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source IN ('ethics', 'hatvp-mobility-opinions')
              AND knowledge.hatvp_analysis_binding_withdrawal_matches(opinion_id, request_key, document_version, digest,
                  attempt_id, withdrawal.source, withdrawal.scope, withdrawal.external_id)
        );
    $$;

    CREATE FUNCTION knowledge.redact_withdrawn_document_analysis(withdrawn_source text, withdrawn_scope text,
        withdrawn_key text) RETURNS void LANGUAGE plpgsql AS $$
    DECLARE
        affected uuid[];
    BEGIN
        WITH withdrawn AS (
            UPDATE knowledge.document_analysis_binding AS binding
            SET withdrawn_at = transaction_timestamp()
            WHERE binding.kind = 'hatvp-mobility-opinions' AND binding.withdrawn_at IS NULL
              AND knowledge.hatvp_analysis_binding_withdrawal_matches(binding.catalogue_observation_id, binding.request_key,
                  binding.document_version, binding.document_sha256, binding.attempt_id, withdrawn_source, withdrawn_scope, withdrawn_key)
            RETURNING attempt_id
        )
        SELECT array_agg(DISTINCT attempt_id) INTO affected FROM withdrawn;

        -- Recheck for another live binding after any concurrent withdrawal has released the attempt.
        PERFORM attempt.id FROM knowledge.document_analysis_attempt AS attempt
        WHERE attempt.id = ANY(affected) ORDER BY attempt.id FOR NO KEY UPDATE;

        UPDATE knowledge.document_analysis_attempt AS attempt
        SET request_json = NULL, response_json = NULL, validation_reason = NULL,
            payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
        WHERE attempt.id = ANY(affected) AND attempt.payload_redacted_at IS NULL
          AND NOT EXISTS (
              SELECT FROM knowledge.document_analysis_binding AS binding
              WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
          );
    END;
    $$;

    CREATE FUNCTION knowledge.lock_document_analysis_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        PERFORM revision FROM ingestion.source WHERE key = NEW.source FOR NO KEY UPDATE;
        RETURN NEW;
    END;
    $$;

    CREATE TRIGGER lock_hatvp_mobility_analysis_withdrawal
        BEFORE INSERT ON ingestion.withdrawal
        FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions'))
        EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();

    CREATE FUNCTION knowledge.redact_document_analysis_on_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
        PERFORM knowledge.redact_withdrawn_document_analysis(NEW.source, NEW.scope, NEW.external_id);
        RETURN NULL;
    END;
    $$;

    CREATE TRIGGER redact_document_analysis_on_withdrawal
        AFTER INSERT ON ingestion.withdrawal
        FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions'))
        EXECUTE FUNCTION knowledge.redact_document_analysis_on_withdrawal();

    CREATE FUNCTION knowledge.redact_document_analysis_proposals() RETURNS trigger LANGUAGE plpgsql AS $$
    DECLARE
        proposal_batches uuid[];
    BEGIN
        SELECT array_agg(DISTINCT batch.id) INTO proposal_batches
        FROM knowledge.document_analysis_binding AS binding
        JOIN ingestion.batch AS batch ON batch.id = binding.proposal_batch_id
        WHERE binding.attempt_id = NEW.id AND batch.source = 'hatvp-mobility-opinions'
          AND batch.publication_scope = binding.request_key || ':responses:' || replace(NEW.id::text, '-', '')
          AND NOT EXISTS (SELECT FROM events.event_journal AS event WHERE event.import_id = batch.id);

        DELETE FROM ingestion.observation_withdrawal_key AS alias USING ingestion.observation AS observed
        WHERE alias.observation_id = observed.id AND observed.batch_id = ANY (proposal_batches)
          AND observed.visibility = 'restricted';

        DELETE FROM ingestion.observation WHERE batch_id = ANY (proposal_batches) AND visibility = 'restricted';
        RETURN NULL;
    END;
    $$;

    CREATE TRIGGER redact_document_analysis_proposals
        AFTER UPDATE OF payload_redacted_at ON knowledge.document_analysis_attempt
        FOR EACH ROW WHEN (OLD.payload_redacted_at IS NULL AND NEW.payload_redacted_at IS NOT NULL)
        EXECUTE FUNCTION knowledge.redact_document_analysis_proposals();
END;
$migration$;
