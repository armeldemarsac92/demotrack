CREATE TABLE knowledge.concept_decision_question (
    reuse_key text PRIMARY KEY CHECK (reuse_key ~ '^[0-9a-f]{64}$'),
    contract_version text NOT NULL CHECK (contract_version <> ''),
    prompt_version text NOT NULL CHECK (prompt_version <> ''),
    left_label text NOT NULL CHECK (left_label <> ''),
    left_scope text NOT NULL,
    right_label text NOT NULL CHECK (right_label <> ''),
    right_scope text NOT NULL,
    enqueued_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    result_attempt_id uuid REFERENCES knowledge.document_analysis_attempt (id),
    probability numeric CHECK (probability BETWEEN 0 AND 1),
    refused boolean NOT NULL DEFAULT false,
    CHECK (NOT refused OR probability IS NULL),
    CHECK ((result_attempt_id IS NOT NULL) = (probability IS NOT NULL OR refused))
);
