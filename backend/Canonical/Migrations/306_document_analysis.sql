CREATE TABLE knowledge.document_analysis_daily_budget (
    budget_day date PRIMARY KEY,
    reserved_usd numeric NOT NULL DEFAULT 0 CHECK (reserved_usd >= 0),
    settled_usd numeric NOT NULL DEFAULT 0 CHECK (settled_usd >= 0)
);

CREATE TABLE knowledge.document_analysis_attempt (
    id uuid PRIMARY KEY,
    reuse_key text NOT NULL CHECK (reuse_key ~ '^[0-9a-f]{64}$'),
    model text NOT NULL CHECK (model <> ''),
    contract_version text NOT NULL CHECK (contract_version <> ''),
    prompt_version text NOT NULL CHECK (prompt_version <> ''),
    schema_version text NOT NULL CHECK (schema_version <> ''),
    pricing_version text NOT NULL CHECK (pricing_version <> ''),
    request_sha256 text NOT NULL CHECK (request_sha256 ~ '^[0-9a-f]{64}$'),
    request_json text NOT NULL CHECK (request_json <> ''),
    origin_kind text NOT NULL CHECK (origin_kind <> ''),
    origin_request_key text NOT NULL CHECK (origin_request_key <> ''),
    origin_lease_token uuid NOT NULL,
    budget_day date NOT NULL REFERENCES knowledge.document_analysis_daily_budget (budget_day),
    reserved_cost_usd numeric NOT NULL CHECK (reserved_cost_usd > 0 AND reserved_cost_usd <= 10),
    settled_cost_usd numeric CHECK (settled_cost_usd >= 0),
    status text NOT NULL CHECK (status IN ('submission_started', 'outcome_unknown', 'response_received',
                                          'retryable_failure', 'permanent_failure')),
    submitted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    remote_id text,
    response_json text,
    usage_json jsonb,
    validation_outcome text CHECK (validation_outcome <> ''),
    validated_at timestamptz,
    CHECK (status NOT IN ('submission_started', 'outcome_unknown') OR settled_cost_usd IS NULL),
    CHECK ((status = 'response_received') = (response_json IS NOT NULL)),
    CHECK ((validation_outcome IS NULL) = (validated_at IS NULL))
);

CREATE UNIQUE INDEX document_analysis_selected_attempt
    ON knowledge.document_analysis_attempt (reuse_key)
    WHERE status IN ('submission_started', 'outcome_unknown', 'response_received', 'permanent_failure');

CREATE TABLE knowledge.document_analysis_binding (
    attempt_id uuid NOT NULL REFERENCES knowledge.document_analysis_attempt (id),
    catalogue_observation_id bigint NOT NULL REFERENCES ingestion.ethics_opinion_observation (observation_id),
    kind text NOT NULL CHECK (kind <> ''),
    request_key text NOT NULL CHECK (request_key <> ''),
    input_revision bigint NOT NULL CHECK (input_revision > 0),
    documentary_generation bigint NOT NULL CHECK (documentary_generation >= 0),
    document_sha256 text NOT NULL CHECK (document_sha256 ~ '^[0-9a-f]{64}$'),
    document_version text NOT NULL CHECK (document_version <> ''),
    bound_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    admitted_batch_id uuid REFERENCES ingestion.batch (id),
    admitted_at timestamptz,
    PRIMARY KEY (attempt_id, catalogue_observation_id, kind, request_key, input_revision,
                 documentary_generation, document_sha256, document_version),
    CHECK ((admitted_batch_id IS NULL) = (admitted_at IS NULL))
);

CREATE UNIQUE INDEX document_analysis_single_admission
    ON knowledge.document_analysis_binding (catalogue_observation_id, kind, request_key, documentary_generation,
                                            document_sha256, document_version)
    WHERE admitted_batch_id IS NOT NULL;

ALTER TABLE knowledge.enrichment_request
    ADD COLUMN analysis_budget_wait_usd numeric CHECK (analysis_budget_wait_usd > 0 AND analysis_budget_wait_usd <= 10),
    ADD COLUMN analysis_budget_wait_key text CHECK (analysis_budget_wait_key ~ '^[0-9a-f]{64}$'),
    ADD CHECK ((analysis_budget_wait_usd IS NULL) = (analysis_budget_wait_key IS NULL));
