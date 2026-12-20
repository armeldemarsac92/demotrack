-- A shared comparison uses the content of every approved edition. Its publication
-- binding still belongs to the current edition alone.
CREATE TABLE knowledge.document_analysis_dependency (
    attempt_id uuid NOT NULL REFERENCES knowledge.document_analysis_attempt(id),
    source text NOT NULL,
    document_id bigint NOT NULL,
    observation_id bigint REFERENCES ingestion.observation(id),
    withdrawn_at timestamptz,
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document(source, id),
    UNIQUE NULLS NOT DISTINCT (attempt_id, document_id, observation_id)
);
CREATE INDEX active_analysis_dependency_document ON knowledge.document_analysis_dependency(document_id)
    WHERE withdrawn_at IS NULL;
CREATE INDEX active_analysis_dependency_source ON knowledge.document_analysis_dependency(source)
    WHERE withdrawn_at IS NULL;

-- The loss of any piece revokes the whole paid envelope, including every
-- compatible reuse. Keep the reservation/status so an uncertain submission
-- still excludes another charge. Mark dependencies before retiring the bindings,
-- which can themselves trigger withdrawal of linked public observations.
CREATE FUNCTION knowledge.retire_joint_document_analyses(affected uuid[]) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF affected IS NULL THEN RETURN; END IF;
    UPDATE knowledge.document_analysis_dependency SET withdrawn_at = transaction_timestamp()
    WHERE attempt_id = ANY(affected) AND withdrawn_at IS NULL;

    UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
    WHERE attempt_id = ANY(affected) AND withdrawn_at IS NULL;

    PERFORM id FROM knowledge.document_analysis_attempt WHERE id = ANY(affected)
        ORDER BY id FOR NO KEY UPDATE;
    UPDATE knowledge.document_analysis_attempt
    SET request_json = NULL, response_json = NULL, validation_reason = NULL,
        payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
    WHERE id = ANY(affected) AND payload_redacted_at IS NULL;
END;
$$;

-- Preserve the ordinary reading rule: independent editions may continue to
-- support their own reading if another compatible edition is withdrawn.
CREATE OR REPLACE FUNCTION knowledge.retire_document_reading() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected uuid[];
BEGIN
    IF NEW.analysis_input IS NOT NULL THEN
        RAISE EXCEPTION 'A corrected capture needs a new document version';
    END IF;

    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM knowledge.document_analysis_dependency
    WHERE document_id = OLD.id AND withdrawn_at IS NULL;
    PERFORM knowledge.retire_joint_document_analyses(affected);

    WITH retired AS (
        UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
        WHERE input_document_id = OLD.id AND withdrawn_at IS NULL
        RETURNING attempt_id
    )
    SELECT array_agg(DISTINCT attempt_id) INTO affected FROM retired;

    PERFORM id FROM knowledge.document_analysis_attempt WHERE id = ANY(affected)
        ORDER BY id FOR NO KEY UPDATE;
    UPDATE knowledge.document_analysis_attempt AS a
    SET request_json = NULL, response_json = NULL, validation_reason = NULL,
        payload_redacted_at = transaction_timestamp(), updated_at = clock_timestamp()
    WHERE a.id = ANY(affected) AND a.payload_redacted_at IS NULL
      AND NOT EXISTS (SELECT FROM knowledge.document_analysis_binding AS b
                      WHERE b.attempt_id = a.id AND b.withdrawn_at IS NULL);
    RETURN NEW;
END;
$$;

-- The historical observation can be withdrawn independently of its capture
-- (including a record key, an alias, or the document of its original batch).
-- Visit only the active dependencies of the affected source and match the
-- actual journal entry, even after an unrelated correction to visibility.
CREATE OR REPLACE FUNCTION knowledge.withdraw_document_reading() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    changed_source text := to_jsonb(NEW) ->> 'source';
    affected uuid[];
BEGIN
    IF changed_source IS NULL THEN
        SELECT source INTO changed_source FROM ingestion.batch WHERE id = NEW.batch_id;
    END IF;
    UPDATE ingestion.document SET analysis_input = NULL WHERE id IN (
        SELECT id FROM ingestion.document_reading_restriction WHERE source = changed_source
        UNION ALL SELECT id FROM ingestion.legacy_reading_restriction WHERE source = changed_source);

    IF TG_TABLE_NAME = 'withdrawal' THEN
        SELECT array_agg(DISTINCT d.attempt_id) INTO affected
        FROM knowledge.document_analysis_dependency d
        JOIN ingestion.document capture ON capture.id = d.document_id
        LEFT JOIN ingestion.observation proof ON proof.id = d.observation_id
        LEFT JOIN ingestion.batch b ON b.id = proof.batch_id
        LEFT JOIN ingestion.document edition ON edition.id = b.document_id
        WHERE d.source = changed_source AND d.withdrawn_at IS NULL AND (
            (NEW.scope = 'document' AND NEW.external_id = ANY(capture.withdrawal_keys || coalesce(edition.withdrawal_keys, '{}')))
            OR (NEW.scope = 'observation' AND NEW.external_id IN (proof.external_id, proof.source_record_id))
            OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key k
                       WHERE (k.observation_id, k.scope, k.external_id) = (d.observation_id, NEW.scope, NEW.external_id)));
    ELSIF TG_TABLE_NAME = 'withdrawal_group' THEN
        SELECT array_agg(DISTINCT d.attempt_id) INTO affected
        FROM knowledge.document_analysis_dependency d
        JOIN ingestion.observation_exclusion_group g ON g.observation_id = d.observation_id
        WHERE d.source = changed_source AND d.withdrawn_at IS NULL AND g.group_key = NEW.group_key
          AND NOT g.member_key = ANY(NEW.retained_keys);
    END IF;
    PERFORM knowledge.retire_joint_document_analyses(affected);
    RETURN NEW;
END;
$$;

-- Direct journal writers must serialize with the same source lock as intake
-- and analysis. Existing catalogue locks run before this one.
CREATE TRIGGER lock_reading_withdrawal BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal();
