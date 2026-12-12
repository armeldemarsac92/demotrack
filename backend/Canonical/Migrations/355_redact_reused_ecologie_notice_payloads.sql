CREATE FUNCTION knowledge.withdraw_reused_ecologie_notice_bindings() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    -- All bindings of this notice attempt share one immutable provider payload.
    -- Propagate the withdrawal before the caller checks for active bindings.
    WITH siblings AS (
        UPDATE knowledge.document_analysis_binding AS binding
        SET withdrawn_at = NEW.withdrawn_at
        WHERE binding.attempt_id = NEW.attempt_id
          AND binding.kind = NEW.kind
          AND binding.document_version = NEW.document_version
          AND binding.withdrawn_at IS NULL
        RETURNING binding.input_document_id
    )
    UPDATE ingestion.document AS captured
    SET analysis_input = NULL
    WHERE captured.source = NEW.kind
      AND captured.version = 'analysis-input:' || NEW.document_version
      AND captured.analysis_input IS NOT NULL
      AND captured.id IN (SELECT input_document_id FROM siblings);

    RETURN NULL;
END;
$$;

CREATE TRIGGER withdraw_reused_ecologie_notice_bindings
    AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL
        AND NEW.kind = 'ecologie-biographies' AND NEW.document_version = 'ecologie-biography-notice-v1')
    EXECUTE FUNCTION knowledge.withdraw_reused_ecologie_notice_bindings();
