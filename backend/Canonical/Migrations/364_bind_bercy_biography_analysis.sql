INSERT INTO ingestion.withdrawal (source, scope, external_id, recorded_at)
SELECT source, scope, 'publication:' || encode(sha256(convert_to(external_id, 'UTF8')), 'hex'), recorded_at
FROM ingestion.withdrawal
WHERE source = 'bercy-biographies' AND scope = 'document' AND external_id ~ '^[1-9][0-9]{0,9}$'
ON CONFLICT DO NOTHING;

ALTER TABLE knowledge.document_analysis_binding
    DROP CONSTRAINT document_analysis_binding_source_reference,
    ADD CONSTRAINT document_analysis_binding_source_reference CHECK (
        CASE WHEN kind IN ('senat-hearings', 'jorf', 'bodacc', 'ecologie-biographies', 'assemblee-hearings', 'bercy-biographies') THEN
            catalogue_observation_id IS NULL AND input_document_id IS NOT NULL
            AND (kind = 'bodacc' OR input_document_id = input_revision)
            AND (kind <> 'bercy-biographies' OR (document_version = 'bercy-biography-notice-v1'
                 AND request_key ~ '^bercy-biographies:notice:[1-9][0-9]{0,9}$'))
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
        WHEN 'ecologie-biographies' THEN EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
              AND (withdrawal.scope || ':' || withdrawal.external_id) = ANY (document_aliases)
        ) OR (document_version = 'ecologie-biography-notice-v1' AND EXISTS (
            SELECT FROM ingestion.withdrawal_group AS guard WHERE guard.source = kind
              AND ('group:' || guard.group_key) = ANY (document_aliases)
        )) OR EXISTS (
            SELECT FROM ingestion.document AS captured
            WHERE (captured.source, captured.external_id, captured.version, captured.sha256) =
                  (kind, request_key, 'analysis-input:' || document_version, digest)
              AND captured.analysis_input IS NULL
        )
        WHEN 'assemblee-hearings' THEN EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
              AND knowledge.assembly_hearing_analysis_withdrawal_matches(request_key, document_aliases,
                  withdrawal.scope, withdrawal.external_id)
        ) OR EXISTS (
            SELECT FROM ingestion.document AS captured
            WHERE (captured.source, captured.external_id, captured.version, captured.sha256) =
                  (kind, request_key, 'analysis-input:' || document_version, digest)
              AND captured.analysis_input IS NULL
        )
        WHEN 'bercy-biographies' THEN document_version IS NOT DISTINCT FROM 'bercy-biography-notice-v1' AND (
            EXISTS (
                SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
                  AND (withdrawal.scope || ':' || withdrawal.external_id) = ANY (document_aliases)
            ) OR EXISTS (
                SELECT FROM ingestion.document AS captured
                WHERE (captured.source, captured.external_id, captured.version, captured.sha256) =
                      (kind, request_key, 'analysis-input:' || document_version, digest)
                  AND captured.analysis_input IS NULL
            )
        )
        ELSE false
    END;
$$;

CREATE OR REPLACE FUNCTION knowledge.redact_withdrawn_document_analysis(withdrawn_source text, withdrawn_scope text,
    withdrawn_key text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected_attempts uuid[];
    affected_inputs bigint[];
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
            WHEN 'ecologie-biographies' THEN binding.kind = withdrawn_source
                AND ((withdrawn_scope || ':' || withdrawn_key) = ANY (binding.document_aliases)
                  OR EXISTS (
                      SELECT FROM ingestion.observation AS observed
                      WHERE observed.batch_id = binding.admitted_batch_id
                        -- Notice attempts share a batch. Attribute each output to its source notice.
                        AND (binding.document_version <> 'ecologie-biography-notice-v1' OR EXISTS (
                            SELECT FROM ingestion.observation_document AS linked
                            JOIN ingestion.document AS notice ON notice.id = linked.document_id
                            JOIN ingestion.document AS captured ON captured.id = binding.input_document_id
                            WHERE linked.observation_id = observed.id AND notice.url = captured.url
                        ))
                        AND ((withdrawn_scope = 'observation'
                              AND withdrawn_key IN (observed.external_id, observed.source_record_id))
                          OR EXISTS (
                              SELECT FROM ingestion.observation_withdrawal_key AS alias
                              WHERE alias.observation_id = observed.id
                                AND (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key)
                          ) OR (withdrawn_scope = 'group' AND EXISTS (
                              SELECT FROM ingestion.observation_exclusion_group AS membership
                              JOIN ingestion.withdrawal_group AS guard ON guard.group_key = membership.group_key
                                  AND guard.source = withdrawn_source
                              WHERE membership.observation_id = observed.id AND guard.group_key = withdrawn_key
                                AND NOT (coalesce(membership.member_key, observed.external_id) = ANY (guard.retained_keys))
                          )))
                  ))
            WHEN 'assemblee-hearings' THEN binding.kind = withdrawn_source
                AND knowledge.assembly_hearing_analysis_withdrawal_matches(binding.request_key,
                    binding.document_aliases, withdrawn_scope, withdrawn_key)
            WHEN 'bercy-biographies' THEN binding.kind = withdrawn_source
                AND binding.document_version = 'bercy-biography-notice-v1'
                AND ((withdrawn_scope || ':' || withdrawn_key) = ANY (binding.document_aliases)
                  OR EXISTS (
                      -- One admitted collection contains several notices; only the linked notice owns this proof.
                      SELECT FROM ingestion.observation AS observed
                      JOIN ingestion.observation_document AS linked ON linked.observation_id = observed.id
                      JOIN ingestion.document AS notice ON notice.id = linked.document_id
                      WHERE observed.batch_id = binding.admitted_batch_id
                        AND notice.source = binding.kind
                        AND notice.external_id = substr(binding.request_key, length('bercy-biographies:notice:') + 1)
                        AND ((withdrawn_scope = 'observation'
                              AND withdrawn_key IN (observed.external_id, observed.source_record_id))
                          OR EXISTS (
                              SELECT FROM ingestion.observation_withdrawal_key AS alias
                              WHERE alias.observation_id = observed.id
                                AND (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key)
                          ))
                  ))
            ELSE binding.kind = 'hatvp-mobility-opinions'
                AND knowledge.hatvp_analysis_binding_withdrawal_matches(binding.catalogue_observation_id,
                    binding.request_key, binding.document_version, binding.document_sha256, binding.attempt_id,
                    withdrawn_source, withdrawn_scope, withdrawn_key)
            END
        RETURNING attempt_id, input_document_id
    )
    SELECT array_agg(DISTINCT attempt_id), array_agg(DISTINCT input_document_id)
    INTO affected_attempts, affected_inputs FROM withdrawn;

    IF withdrawn_source = 'ecologie-biographies' THEN
        UPDATE ingestion.document AS captured
        SET analysis_input = NULL
        WHERE captured.source = withdrawn_source
          AND captured.version IN ('analysis-input:ecologie-biography-responses-v1',
              'analysis-input:ecologie-biography-notice-v1')
          AND captured.analysis_input IS NOT NULL
          AND (captured.id = ANY (affected_inputs)
               OR ((withdrawn_scope IN ('document', 'observation')
                    OR captured.version = 'analysis-input:ecologie-biography-notice-v1')
                   AND captured.analysis_input -> 'Aliases' @> jsonb_build_array(withdrawn_scope || ':' || withdrawn_key)));
    ELSIF withdrawn_source = 'assemblee-hearings' THEN
        UPDATE ingestion.document AS captured
        SET analysis_input = NULL
        WHERE captured.source = withdrawn_source
          AND starts_with(captured.version, 'analysis-input:assembly-hearing-responses-v1:')
          AND captured.analysis_input IS NOT NULL
          AND knowledge.assembly_hearing_analysis_withdrawal_matches(captured.external_id,
              ARRAY[captured.url], withdrawn_scope, withdrawn_key);
    ELSIF withdrawn_source = 'bercy-biographies' THEN
        UPDATE ingestion.document AS captured
        SET analysis_input = NULL
        WHERE captured.source = withdrawn_source
          AND captured.version = 'analysis-input:bercy-biography-notice-v1'
          AND captured.analysis_input IS NOT NULL
          AND (captured.id = ANY (affected_inputs)
               OR captured.analysis_input -> 'Aliases' @> jsonb_build_array(withdrawn_scope || ':' || withdrawn_key));
    END IF;

    PERFORM attempt.id FROM knowledge.document_analysis_attempt AS attempt
    WHERE attempt.id = ANY(affected_attempts) ORDER BY attempt.id FOR NO KEY UPDATE;

    UPDATE knowledge.document_analysis_attempt AS attempt
    SET request_json = NULL, response_json = NULL, validation_reason = NULL,
        payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
    WHERE attempt.id = ANY(affected_attempts) AND attempt.payload_redacted_at IS NULL
      AND NOT EXISTS (
          SELECT FROM knowledge.document_analysis_binding AS binding
          WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
      );
END;
$$;

-- A withdrawal can arrive before an attempt has bound the captured notice.
CREATE TRIGGER lock_bercy_biography_analysis_withdrawal
    BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'bercy-biographies')
    EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();

CREATE TRIGGER redact_bercy_biography_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'bercy-biographies')
    EXECUTE FUNCTION knowledge.redact_document_analysis_on_withdrawal();

ALTER FUNCTION knowledge.withdraw_reused_ecologie_notice_bindings() RENAME TO withdraw_reused_biography_notice_bindings;

CREATE TRIGGER withdraw_reused_bercy_notice_bindings
    AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL
        AND NEW.kind = 'bercy-biographies' AND NEW.document_version = 'bercy-biography-notice-v1')
    EXECUTE FUNCTION knowledge.withdraw_reused_biography_notice_bindings();
