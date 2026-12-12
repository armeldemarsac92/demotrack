ALTER TABLE knowledge.document_analysis_binding
    DROP CONSTRAINT document_analysis_binding_pkey,
    ALTER COLUMN catalogue_observation_id DROP NOT NULL,
    ADD COLUMN input_document_id bigint,
    ADD COLUMN document_aliases text[],
    ADD FOREIGN KEY (kind, input_document_id) REFERENCES ingestion.document (source, id),
    ADD CONSTRAINT document_analysis_binding_identity UNIQUE NULLS NOT DISTINCT
        (attempt_id, catalogue_observation_id, kind, request_key, input_revision,
         documentary_generation, document_sha256, document_version),
    ADD CONSTRAINT document_analysis_binding_source_reference CHECK (
        CASE WHEN kind = 'senat-hearings' THEN
            catalogue_observation_id IS NULL AND input_document_id IS NOT NULL AND input_document_id = input_revision
            AND CASE WHEN array_ndims(document_aliases) = 1 THEN
                array_position(document_aliases, NULL) IS NULL AND array_position(document_aliases, '') IS NULL
                ELSE false END
        ELSE catalogue_observation_id IS NOT NULL AND input_document_id IS NULL AND document_aliases IS NULL
        END
    );

DROP INDEX knowledge.document_analysis_single_admission;
CREATE UNIQUE INDEX document_analysis_single_admission
    ON knowledge.document_analysis_binding (catalogue_observation_id, kind, request_key, documentary_generation,
                                            document_sha256, document_version) NULLS NOT DISTINCT
    WHERE admitted_batch_id IS NOT NULL;

CREATE FUNCTION knowledge.senate_analysis_withdrawal_matches(request_key text, document_version text, digest text,
    document_aliases text[], withdrawn_scope text, withdrawn_key text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT CASE withdrawn_scope
        WHEN 'document' THEN withdrawn_key = ANY (
            ingestion.document_withdrawal_keys('senat-hearings', request_key, document_version, digest)
            || document_aliases)
        WHEN 'observation' THEN withdrawn_key = request_key OR starts_with(withdrawn_key, request_key || ':')
        ELSE false
    END;
$$;

CREATE FUNCTION knowledge.document_analysis_withdrawn(kind text, catalogue_observation_id bigint,
    request_key text, document_version text, digest text, attempt_id uuid, document_aliases text[])
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT CASE kind
        WHEN 'hatvp-mobility-opinions' THEN knowledge.hatvp_analysis_withdrawn(
            catalogue_observation_id, request_key, document_version, digest, attempt_id)
        WHEN 'senat-hearings' THEN EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source = kind
              AND knowledge.senate_analysis_withdrawal_matches(request_key, document_version, digest,
                  document_aliases, withdrawal.scope, withdrawal.external_id)
        )
        ELSE false
    END;
$$;

-- Take the same source lock as the CLI before a direct withdrawal races a new binding.
CREATE FUNCTION knowledge.lock_senate_analysis_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM revision FROM ingestion.source WHERE key = NEW.source FOR NO KEY UPDATE;
    RETURN NEW;
END;
$$;

CREATE TRIGGER lock_senate_analysis_withdrawal
    BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'senat-hearings')
    EXECUTE FUNCTION knowledge.lock_senate_analysis_withdrawal();

CREATE FUNCTION knowledge.redact_withdrawn_document_analysis(withdrawn_source text, withdrawn_scope text,
    withdrawn_key text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected uuid[];
BEGIN
    WITH withdrawn AS (
        UPDATE knowledge.document_analysis_binding AS binding
        SET withdrawn_at = transaction_timestamp()
        WHERE binding.withdrawn_at IS NULL AND CASE withdrawn_source
            WHEN 'senat-hearings' THEN binding.kind = withdrawn_source
                AND knowledge.senate_analysis_withdrawal_matches(binding.request_key, binding.document_version,
                    binding.document_sha256, binding.document_aliases, withdrawn_scope, withdrawn_key)
            ELSE binding.kind = 'hatvp-mobility-opinions'
                AND knowledge.hatvp_analysis_binding_withdrawal_matches(binding.catalogue_observation_id,
                    binding.request_key, binding.document_version, binding.document_sha256, binding.attempt_id,
                    withdrawn_source, withdrawn_scope, withdrawn_key)
            END
        RETURNING attempt_id
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM withdrawn;

    -- Lock bindings before attempts, then recheck for another independently authorized binding.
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

CREATE OR REPLACE FUNCTION knowledge.redact_withdrawn_hatvp_analysis(withdrawn_source text, withdrawn_scope text,
    withdrawn_key text) RETURNS void LANGUAGE sql AS $$
    SELECT knowledge.redact_withdrawn_document_analysis(withdrawn_source, withdrawn_scope, withdrawn_key)
    WHERE withdrawn_source IN ('ethics', 'hatvp-mobility-opinions');
$$;

CREATE FUNCTION knowledge.redact_document_analysis_on_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.redact_withdrawn_document_analysis(NEW.source, NEW.scope, NEW.external_id);
    RETURN NULL;
END;
$$;

DROP TRIGGER redact_hatvp_analysis_on_withdrawal ON ingestion.withdrawal;
CREATE TRIGGER redact_document_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions', 'senat-hearings'))
    EXECUTE FUNCTION knowledge.redact_document_analysis_on_withdrawal();
DROP FUNCTION knowledge.redact_hatvp_analysis_on_withdrawal();

CREATE OR REPLACE FUNCTION knowledge.document_analysis_response_ready(source_key text, opinion_key text, revision bigint,
    generation bigint, correlation text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.document_analysis_binding AS binding
        JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
        WHERE (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
              (source_key, opinion_key, revision, generation)
          AND binding.withdrawn_at IS NULL AND attempt.status = 'response_received'
          AND attempt.payload_redacted_at IS NULL AND attempt.id::text = correlation
          AND CASE WHEN source_key = 'senat-hearings' THEN EXISTS (
              SELECT FROM ingestion.document AS document
              WHERE (document.source, document.id, document.external_id, document.version, document.sha256) =
                    (binding.kind, binding.input_revision, binding.request_key,
                     'analysis-input:' || binding.document_version, binding.document_sha256)
                AND document.id = binding.input_document_id AND document.url = ANY (binding.document_aliases)
                AND NOT knowledge.document_analysis_withdrawn(binding.kind, binding.catalogue_observation_id,
                    binding.request_key, binding.document_version, binding.document_sha256, binding.attempt_id,
                    binding.document_aliases)
          ) ELSE EXISTS (
              SELECT FROM read_model.prevention_proof AS proof WHERE proof.id = binding.catalogue_observation_id
          ) END
    );
$$;
