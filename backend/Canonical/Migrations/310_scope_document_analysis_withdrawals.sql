CREATE FUNCTION knowledge.hatvp_analysis_proposal_withdrawal_key(withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT withdrawn_source = 'hatvp-mobility-opinions' AND (
        (withdrawn_scope = 'document' AND withdrawn_key NOT LIKE '%://%'
            AND withdrawn_key ~ '^.+:responses:[0-9a-f]{32}$')
        OR (withdrawn_scope = 'observation'
            AND withdrawn_key ~ '^hatvp-mobility-opinions:.+:responses:[0-9a-f]{32}(:|$)')
    );
$$;

CREATE FUNCTION knowledge.hatvp_analysis_binding_withdrawal_matches(opinion_id bigint, request_key text,
    document_version text, digest text, attempt_id uuid, withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT CASE
        WHEN attempt_id IS NOT NULL AND withdrawn_source = 'hatvp-mobility-opinions' AND (
            (withdrawn_scope = 'document' AND withdrawn_key = ANY (
                ingestion.document_withdrawal_keys(withdrawn_source, proposal.document_key, document_version, digest)
                || ARRAY[proposal.scope]))
            OR (withdrawn_scope = 'observation' AND (
                withdrawn_key = proposal.document_key OR starts_with(withdrawn_key, proposal.document_key || ':')))
        ) THEN true
        WHEN knowledge.hatvp_analysis_proposal_withdrawal_key(withdrawn_source, withdrawn_scope, withdrawn_key) THEN false
        ELSE knowledge.hatvp_analysis_withdrawal_matches(opinion_id, request_key, document_version, digest,
            withdrawn_source, withdrawn_scope, withdrawn_key)
    END
    FROM (SELECT request_key || ':responses:' || replace(attempt_id::text, '-', '') AS scope) AS scoped
    CROSS JOIN LATERAL (SELECT scoped.scope, withdrawn_source || ':' || scoped.scope AS document_key) AS proposal;
$$;

CREATE FUNCTION knowledge.hatvp_analysis_withdrawn(opinion_id bigint, request_key text, document_version text,
    digest text, attempt_id uuid)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('ethics', 'hatvp-mobility-opinions')
          AND knowledge.hatvp_analysis_binding_withdrawal_matches(opinion_id, request_key, document_version, digest,
              attempt_id, withdrawal.source, withdrawal.scope, withdrawal.external_id)
    );
$$;

CREATE OR REPLACE FUNCTION knowledge.hatvp_analysis_withdrawn(opinion_id bigint, request_key text, document_version text, digest text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT knowledge.hatvp_analysis_withdrawn(opinion_id, request_key, document_version, digest, NULL::uuid);
$$;

CREATE OR REPLACE FUNCTION knowledge.redact_withdrawn_hatvp_analysis(withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS void LANGUAGE plpgsql AS $$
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

    -- Wait for any other alias withdrawal, then refresh visibility before checking the remaining bindings.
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

DO $$
DECLARE
    withdrawal record;
BEGIN
    FOR withdrawal IN SELECT source, scope, external_id FROM ingestion.withdrawal
        WHERE source = 'hatvp-mobility-opinions'
          AND knowledge.hatvp_analysis_proposal_withdrawal_key(source, scope, external_id) LOOP
        PERFORM knowledge.redact_withdrawn_hatvp_analysis(withdrawal.source, withdrawal.scope, withdrawal.external_id);
    END LOOP;
END;
$$;
