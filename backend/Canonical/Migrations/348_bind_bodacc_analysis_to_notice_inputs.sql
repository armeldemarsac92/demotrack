ALTER TABLE knowledge.document_analysis_binding
    DROP CONSTRAINT document_analysis_binding_source_reference,
    ADD CONSTRAINT document_analysis_binding_source_reference CHECK (
        CASE WHEN kind IN ('senat-hearings', 'jorf', 'bodacc') THEN
            catalogue_observation_id IS NULL AND input_document_id IS NOT NULL
            AND (kind = 'bodacc' OR input_document_id = input_revision)
            AND CASE WHEN array_ndims(document_aliases) = 1 THEN
                array_position(document_aliases, NULL) IS NULL AND array_position(document_aliases, '') IS NULL
                ELSE false END
        ELSE catalogue_observation_id IS NOT NULL AND input_document_id IS NULL AND document_aliases IS NULL
        END
    );

CREATE OR REPLACE FUNCTION knowledge.document_analysis_withdrawn(kind text, catalogue_observation_id bigint,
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
        WHEN 'bodacc' THEN EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
              AND ((withdrawal.scope = 'observation' AND withdrawal.external_id = request_key)
                OR (withdrawal.scope = 'document'
                    AND (withdrawal.external_id = 'bodacc:mandate-check:' || request_key
                         OR withdrawal.external_id = ANY (document_aliases))))
        )
        WHEN 'jorf' THEN EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
              AND withdrawal.scope = 'document' AND withdrawal.external_id = ANY (document_aliases)
        ) OR EXISTS (
            SELECT FROM ingestion.document AS captured
            WHERE (captured.source, captured.external_id, captured.version, captured.sha256) =
                  (kind, request_key, 'analysis-input:' || document_version, digest)
              AND (ingestion.jorf_nominal_proof_is_removed(captured.analysis_input ->> 'TextId',
                       ARRAY[captured.analysis_input ->> 'ArticleId'],
                       (captured.analysis_input ->> 'EditionOrder')::timestamp)
                   OR ingestion.jorf_stock_observation_is_withdrawn(captured.analysis_input ->> 'ArchiveVersion',
                       captured.analysis_input ->> 'ArchiveSha256', (captured.analysis_input ->> 'PublishedOn')::date))
        )
        ELSE false
    END;
$$;

CREATE OR REPLACE FUNCTION knowledge.redact_withdrawn_document_analysis(withdrawn_source text, withdrawn_scope text,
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
            WHEN 'jorf' THEN binding.kind = withdrawn_source
                AND knowledge.document_analysis_withdrawn(binding.kind, NULL, binding.request_key,
                    binding.document_version, binding.document_sha256, binding.attempt_id, binding.document_aliases)
            WHEN 'bodacc' THEN binding.kind = withdrawn_source
                AND ((withdrawn_scope = 'document'
                      AND (withdrawn_key = 'bodacc:mandate-check:' || binding.request_key
                           OR withdrawn_key = ANY (binding.document_aliases)))
                  OR (withdrawn_scope = 'observation'
                      AND (withdrawn_key = binding.request_key OR EXISTS (
                          SELECT FROM ingestion.bodacc_mandate_notice AS proof
                          JOIN ingestion.document AS notice ON notice.id = proof.document_id
                          WHERE proof.batch_id = binding.admitted_batch_id AND notice.version = withdrawn_key))))
            ELSE binding.kind = 'hatvp-mobility-opinions'
                AND knowledge.hatvp_analysis_binding_withdrawal_matches(binding.catalogue_observation_id,
                    binding.request_key, binding.document_version, binding.document_sha256, binding.attempt_id,
                    withdrawn_source, withdrawn_scope, withdrawn_key)
            END
        RETURNING attempt_id
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM withdrawn;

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

CREATE TRIGGER lock_bodacc_analysis_withdrawal
    BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'bodacc')
    EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();

DROP TRIGGER redact_document_analysis_on_withdrawal ON ingestion.withdrawal;
CREATE TRIGGER redact_document_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions', 'senat-hearings', 'bodacc')
                        OR (NEW.source = 'jorf' AND NEW.scope = 'document'))
    EXECUTE FUNCTION knowledge.redact_document_analysis_on_withdrawal();
