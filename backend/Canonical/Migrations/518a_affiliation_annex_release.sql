-- The release may be reviewed after the semantic extraction was completed.
ALTER TABLE knowledge.enrichment_request ADD COLUMN admission_fingerprint text;

-- A public annex release records the independent verification, separately from qualification.
ALTER TABLE knowledge.document_support
    ADD COLUMN hearing_review_id uuid REFERENCES knowledge.document_analysis_attempt(id),
    ADD CHECK (hearing_review_id IS NULL OR (starts_with(scope, 'reading:')
        AND reviewed_field_id IS NULL AND original_observation_id IS NULL AND hearing_review_id <> attempt_id));

CREATE INDEX document_support_hearing_review_idx ON knowledge.document_support(document_id, hearing_review_id)
    WHERE hearing_review_id IS NOT NULL AND withdrawn_at IS NULL;

CREATE FUNCTION knowledge.retire_hearing_review() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE knowledge.document_support SET withdrawn_at = transaction_timestamp(), approved = NULL
    WHERE (document_id, hearing_review_id) = (NEW.input_document_id, NEW.attempt_id) AND withdrawn_at IS NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER retire_hearing_review AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.retire_hearing_review();

DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT p.source, p.scope, p.revision, p.visible OR CASE
            WHEN starts_with(p.scope, 'reading:') THEN EXISTS (
                SELECT FROM ingestion.batch b
                JOIN ingestion.observation o ON o.batch_id = b.id
                JOIN knowledge.document_support s ON (s.source, s.scope, s.external_id) =
                    (b.source, b.publication_scope, o.external_id)
                WHERE (b.source, b.publication_scope, b.revision) = (p.source, p.scope, p.revision)
                  AND s.hearing_review_id IS NOT NULL AND s.withdrawn_at IS NULL AND o.visibility = 'public')
            ELSE false END AS visible
        FROM (%s) p
    $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass, true), ';'));
END
$migration$;
