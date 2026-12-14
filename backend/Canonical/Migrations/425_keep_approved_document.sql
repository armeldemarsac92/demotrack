-- A published citation can only lose its document through a revocation.
-- After retirement, link_document_proofs may select another surviving proof.
CREATE FUNCTION knowledge.keep_approved_document() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND NEW IS NOT DISTINCT FROM OLD THEN RETURN NEW; END IF;
    IF EXISTS (
        SELECT FROM ingestion.observation o
        JOIN ingestion.batch b ON b.id = o.batch_id
        JOIN knowledge.document_support s ON (s.source, s.scope) = (b.source, b.publication_scope)
        WHERE o.id = OLD.observation_id AND s.document_id = OLD.document_id AND s.withdrawn_at IS NULL
          AND o.external_id IN (s.external_id, s.person_key, s.organization_key)
    ) THEN
        RAISE EXCEPTION 'Revoke the approval before detaching its document' USING ERRCODE = '23514';
    END IF;
    RETURN CASE WHEN TG_OP = 'UPDATE' THEN NEW ELSE OLD END;
END
$$;
CREATE TRIGGER keep_approved_document BEFORE DELETE OR UPDATE ON ingestion.observation_document
    FOR EACH ROW EXECUTE FUNCTION knowledge.keep_approved_document();
