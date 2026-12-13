ALTER TABLE knowledge.document_analysis_binding
    DROP CONSTRAINT document_analysis_binding_source_reference,
    ADD CONSTRAINT document_analysis_binding_source_reference CHECK (
        CASE WHEN kind IN ('senat-hearings', 'jorf', 'bodacc', 'ecologie-biographies', 'assemblee-hearings', 'bercy-biographies', 'hatvp') THEN
            catalogue_observation_id IS NULL AND input_document_id IS NOT NULL
            AND (kind = 'bodacc' OR input_document_id = input_revision)
            AND (kind <> 'bercy-biographies' OR (document_version = 'bercy-biography-notice-v1'
                 AND request_key ~ '^bercy-biographies:notice:[1-9][0-9]{0,9}$'))
            AND (kind <> 'hatvp' OR (request_key, document_version) =
                 ('hatvp:declarations:reading', 'hatvp-declaration-roles-v1'))
            AND CASE WHEN array_ndims(document_aliases) = 1 THEN
                array_position(document_aliases, NULL) IS NULL AND array_position(document_aliases, '') IS NULL
                ELSE false END
        ELSE catalogue_observation_id IS NOT NULL AND input_document_id IS NULL AND document_aliases IS NULL
        END
    );

CREATE FUNCTION knowledge.hatvp_declaration_analysis_group_withdrawn(groups jsonb, withdrawn_key text DEFAULT NULL)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM jsonb_array_elements(CASE WHEN jsonb_typeof(groups) = 'array' THEN groups ELSE '[]'::jsonb END)
            AS captured(member)
        JOIN ingestion.withdrawal_group AS guard ON (guard.source, guard.group_key) = ('hatvp', member ->> 'GroupKey')
        WHERE (withdrawn_key IS NULL OR guard.group_key = withdrawn_key)
          AND member ->> 'MemberKey' <> ''
          AND array_position(guard.retained_keys, member ->> 'MemberKey') IS NULL
    );
$$;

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
        WHEN 'hatvp' THEN (request_key, document_version) IS NOT DISTINCT FROM
            ('hatvp:declarations:reading', 'hatvp-declaration-roles-v1') AND (
            EXISTS (
                SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
                  AND (withdrawal.scope || ':' || withdrawal.external_id) = ANY (document_aliases)
            ) OR EXISTS (
                SELECT FROM ingestion.document AS captured
                WHERE (captured.source, captured.external_id, captured.version, captured.sha256) =
                      (kind, request_key, 'analysis-input:' || document_version, digest)
                  AND (captured.analysis_input IS NULL
                       OR knowledge.hatvp_declaration_analysis_group_withdrawn(captured.analysis_input -> 'Groups')
                       OR EXISTS (
                           SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = kind
                             AND captured.analysis_input -> 'Aliases' @> jsonb_build_array(withdrawal.scope || ':' || withdrawal.external_id)
                       ))
            )
        )
        ELSE false
    END;
$$;

CREATE FUNCTION knowledge.redact_hatvp_declaration_analysis(withdrawn_scope text, withdrawn_key text)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    withdrawal_alias text := withdrawn_scope || ':' || withdrawn_key;
    affected_attempts uuid[];
BEGIN
    WITH matching_inputs AS MATERIALIZED (
        SELECT captured.id
        FROM ingestion.document AS captured
        WHERE (captured.source, captured.external_id, captured.version) =
              ('hatvp', 'hatvp:declarations:reading', 'analysis-input:hatvp-declaration-roles-v1')
          AND captured.analysis_input IS NOT NULL
          AND CASE WHEN withdrawn_scope = 'group' THEN
              knowledge.hatvp_declaration_analysis_group_withdrawn(captured.analysis_input -> 'Groups', withdrawn_key)
          ELSE captured.analysis_input -> 'Aliases' @> jsonb_build_array(withdrawal_alias)
               OR EXISTS (
                   SELECT FROM knowledge.document_analysis_binding AS binding
                   WHERE (binding.kind, binding.request_key, binding.document_version, binding.input_revision) =
                         ('hatvp', 'hatvp:declarations:reading', 'hatvp-declaration-roles-v1', captured.id)
                     AND (binding.input_document_id, binding.document_sha256) = (captured.id, captured.sha256)
                     AND binding.withdrawn_at IS NULL
                     AND (withdrawal_alias = ANY (binding.document_aliases) OR EXISTS (
                         -- A newly adopted role ID may not have existed when this export was captured.
                         SELECT FROM ingestion.batch AS admitted
                         JOIN ingestion.document AS export ON (export.source, export.id) = (admitted.source, admitted.document_id)
                         JOIN ingestion.observation AS observed ON observed.batch_id = admitted.id
                         LEFT JOIN ingestion.position_observation AS role ON (role.batch_id, role.observation_id) =
                             (observed.batch_id, observed.id)
                         WHERE (admitted.id, admitted.source) = (binding.admitted_batch_id, binding.kind)
                           AND export.sha256 = captured.analysis_input ->> 'ExportSha256'
                           AND export.version ~ '^declarations[.]xml:v5:[0-9a-f]{64}$'
                           AND observed.kind = 'position'
                           AND captured.analysis_input -> 'Locators' @> jsonb_build_array(observed.locator)
                           AND ((withdrawn_scope = 'observation'
                                 AND withdrawn_key IN (observed.external_id, observed.source_record_id, role.organization_key))
                                OR EXISTS (
                                    SELECT FROM ingestion.observation_withdrawal_key AS alias
                                    WHERE alias.observation_id = observed.id
                                      AND (alias.scope, alias.external_id) = (withdrawn_scope, withdrawn_key)
                                ))
                     ))
               )
          END
    ), matching_attempts AS MATERIALIZED (
        SELECT DISTINCT binding.attempt_id
        FROM knowledge.document_analysis_binding AS binding
        JOIN matching_inputs AS captured ON captured.id = binding.input_revision
        WHERE (binding.kind, binding.request_key, binding.document_version) =
              ('hatvp', 'hatvp:declarations:reading', 'hatvp-declaration-roles-v1')
          AND binding.withdrawn_at IS NULL
    ), withdrawn AS (
        UPDATE knowledge.document_analysis_binding AS binding
        SET withdrawn_at = transaction_timestamp()
        FROM matching_attempts AS matching
        WHERE binding.attempt_id = matching.attempt_id AND binding.withdrawn_at IS NULL
          AND (binding.kind, binding.request_key, binding.document_version) =
              ('hatvp', 'hatvp:declarations:reading', 'hatvp-declaration-roles-v1')
        RETURNING binding.attempt_id, binding.input_document_id
    ), redacted AS (
        UPDATE ingestion.document AS captured
        SET analysis_input = NULL
        WHERE (captured.source, captured.external_id, captured.version) =
              ('hatvp', 'hatvp:declarations:reading', 'analysis-input:hatvp-declaration-roles-v1')
          AND captured.analysis_input IS NOT NULL
          AND (captured.id IN (SELECT id FROM matching_inputs)
               OR captured.id IN (SELECT input_document_id FROM withdrawn))
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected_attempts FROM withdrawn;

    PERFORM attempt.id FROM knowledge.document_analysis_attempt AS attempt
    WHERE attempt.id = ANY (affected_attempts) ORDER BY attempt.id FOR NO KEY UPDATE;

    UPDATE knowledge.document_analysis_attempt AS attempt
    SET request_json = NULL, response_json = NULL, validation_reason = NULL,
        payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
    WHERE attempt.id = ANY (affected_attempts) AND attempt.payload_redacted_at IS NULL
      AND NOT EXISTS (
          SELECT FROM knowledge.document_analysis_binding AS binding
          WHERE binding.attempt_id = attempt.id AND binding.withdrawn_at IS NULL
      );
END;
$$;

CREATE FUNCTION knowledge.redact_hatvp_declaration_analysis_on_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_TABLE_NAME = 'withdrawal_group' THEN
        PERFORM knowledge.redact_hatvp_declaration_analysis('group', NEW.group_key);
    ELSE
        PERFORM knowledge.redact_hatvp_declaration_analysis(NEW.scope, NEW.external_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER lock_hatvp_declaration_analysis_withdrawal
    BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'hatvp')
    EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();

CREATE TRIGGER redact_hatvp_declaration_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source = 'hatvp')
    EXECUTE FUNCTION knowledge.redact_hatvp_declaration_analysis_on_withdrawal();

CREATE TRIGGER lock_hatvp_declaration_analysis_group_withdrawal
    BEFORE INSERT OR UPDATE OF retained_keys ON ingestion.withdrawal_group
    FOR EACH ROW WHEN (NEW.source = 'hatvp')
    EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();

CREATE TRIGGER redact_hatvp_declaration_analysis_on_group_withdrawal
    AFTER INSERT OR UPDATE OF retained_keys ON ingestion.withdrawal_group
    FOR EACH ROW WHEN (NEW.source = 'hatvp')
    EXECUTE FUNCTION knowledge.redact_hatvp_declaration_analysis_on_withdrawal();
