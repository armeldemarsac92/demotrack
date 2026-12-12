CREATE TABLE knowledge.document_analysis_remote_batch (
    id uuid PRIMARY KEY,
    project_id text NOT NULL,
    pricing_version text NOT NULL,
    budget_day date NOT NULL REFERENCES knowledge.document_analysis_daily_budget (budget_day),
    manifest_sha256 text NOT NULL CHECK (manifest_sha256 ~ '^[0-9a-f]{64}$'),
    phase text NOT NULL CHECK (phase IN ('uploading', 'uploaded', 'creating', 'submitted', 'deleting', 'done')),
    input_file_id text,
    remote_id text UNIQUE,
    output_file_id text,
    error_file_id text,
    provider_status text,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    next_check_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE INDEX document_analysis_remote_batch_due
    ON knowledge.document_analysis_remote_batch (project_id, pricing_version, next_check_at)
    WHERE phase <> 'done';

ALTER TABLE knowledge.document_analysis_attempt
    ADD COLUMN batch_project_id text,
    ADD COLUMN remote_batch_id uuid REFERENCES knowledge.document_analysis_remote_batch (id),
    ADD CHECK (batch_project_id IS NOT NULL OR remote_batch_id IS NULL);

CREATE INDEX document_analysis_pending_batch
    ON knowledge.document_analysis_attempt (batch_project_id, pricing_version, budget_day, submitted_at, id)
    WHERE batch_project_id IS NOT NULL AND remote_batch_id IS NULL AND status = 'submission_started';

CREATE INDEX document_analysis_remote_batch_members
    ON knowledge.document_analysis_attempt (remote_batch_id) WHERE remote_batch_id IS NOT NULL;

DROP TRIGGER redact_document_analysis_on_withdrawal ON ingestion.withdrawal;
CREATE TRIGGER redact_document_analysis_on_withdrawal
    AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions', 'senat-hearings')
                        OR (NEW.source = 'jorf' AND NEW.scope = 'document'))
    EXECUTE FUNCTION knowledge.redact_document_analysis_on_withdrawal();

SELECT knowledge.redact_withdrawn_document_analysis('jorf', 'document', '')
WHERE EXISTS (SELECT FROM ingestion.withdrawal WHERE source = 'jorf' AND scope = 'document');
