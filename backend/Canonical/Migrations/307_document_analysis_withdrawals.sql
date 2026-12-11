ALTER TABLE knowledge.document_analysis_attempt
    ADD COLUMN validation_reason text,
    ADD COLUMN payload_redacted_at timestamptz,
    ALTER COLUMN request_json DROP NOT NULL,
    DROP CONSTRAINT document_analysis_attempt_check1,
    ADD CHECK ((request_json IS NULL) = (payload_redacted_at IS NOT NULL)),
    ADD CHECK ((response_json IS NOT NULL) = (status = 'response_received' AND payload_redacted_at IS NULL));

DROP INDEX knowledge.document_analysis_selected_attempt;
CREATE UNIQUE INDEX document_analysis_selected_attempt
    ON knowledge.document_analysis_attempt (reuse_key)
    WHERE status IN ('submission_started', 'outcome_unknown', 'response_received');
CREATE UNIQUE INDEX document_analysis_permanent_failure
    ON knowledge.document_analysis_attempt (reuse_key, request_sha256)
    WHERE status = 'permanent_failure';

ALTER TABLE knowledge.document_analysis_binding ADD COLUMN withdrawn_at timestamptz;

CREATE INDEX document_analysis_binding_request
    ON knowledge.document_analysis_binding (kind, request_key, input_revision, documentary_generation)
    WHERE withdrawn_at IS NULL;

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

CREATE FUNCTION knowledge.hatvp_analysis_withdrawn(opinion_id bigint, request_key text, document_version text, digest text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('ethics', 'hatvp-mobility-opinions')
          AND knowledge.hatvp_analysis_withdrawal_matches(opinion_id, request_key, document_version, digest,
              withdrawal.source, withdrawal.scope, withdrawal.external_id)
    );
$$;

CREATE FUNCTION knowledge.redact_withdrawn_hatvp_analysis(withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected uuid[];
BEGIN
    WITH withdrawn AS (
        UPDATE knowledge.document_analysis_binding AS binding
        SET withdrawn_at = transaction_timestamp()
        WHERE binding.kind = 'hatvp-mobility-opinions' AND binding.withdrawn_at IS NULL
          AND knowledge.hatvp_analysis_withdrawal_matches(binding.catalogue_observation_id, binding.request_key,
              binding.document_version, binding.document_sha256, withdrawn_source, withdrawn_scope, withdrawn_key)
        RETURNING attempt_id
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM withdrawn;

    -- Another independently authorized edition can still retain the shared payload.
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

CREATE FUNCTION knowledge.redact_hatvp_analysis_on_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.redact_withdrawn_hatvp_analysis(NEW.source, NEW.scope, NEW.external_id);
    RETURN NULL;
END;
$$;

CREATE TRIGGER redact_hatvp_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions'))
    EXECUTE FUNCTION knowledge.redact_hatvp_analysis_on_withdrawal();

DO $$
DECLARE
    withdrawal record;
BEGIN
    IF EXISTS (SELECT FROM knowledge.document_analysis_binding) THEN
        FOR withdrawal IN SELECT source, scope, external_id FROM ingestion.withdrawal
            WHERE source IN ('ethics', 'hatvp-mobility-opinions') LOOP
            PERFORM knowledge.redact_withdrawn_hatvp_analysis(withdrawal.source, withdrawal.scope, withdrawal.external_id);
        END LOOP;
    END IF;
END;
$$;

CREATE FUNCTION knowledge.document_analysis_response_ready(source_key text, opinion_key text, revision bigint,
    generation bigint, correlation text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.document_analysis_binding AS binding
        JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
        JOIN read_model.prevention_proof AS proof ON proof.id = binding.catalogue_observation_id
        WHERE (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
              (source_key, opinion_key, revision, generation)
          AND binding.withdrawn_at IS NULL AND attempt.status = 'response_received'
          AND attempt.payload_redacted_at IS NULL AND attempt.id::text = correlation
    );
$$;
