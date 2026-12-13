-- Historical databases already have these tables and their dependent objects.
DO $migration$
BEGIN
    IF to_regclass('knowledge.enrichment_request') IS NULL THEN
        CREATE TABLE knowledge.enrichment_request (
            kind text NOT NULL CHECK (kind <> ''),
            request_key text NOT NULL CHECK (request_key <> ''),
            input_revision bigint NOT NULL CHECK (input_revision > 0),
            priority integer NOT NULL,
            next_attempt_at timestamptz DEFAULT statement_timestamp(),
            lease_token uuid,
            lease_expires_at timestamptz,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            outcome text CHECK (outcome <> ''),
            documentary_input bytea,
            documentary_generation bigint NOT NULL DEFAULT 0,
            continuation text,
            admission_event_id uuid REFERENCES events.event_journal (event_id),
            analysis_budget_wait_usd numeric CHECK (analysis_budget_wait_usd > 0 AND analysis_budget_wait_usd <= 10),
            analysis_budget_wait_key text CHECK (analysis_budget_wait_key ~ '^[0-9a-f]{64}$'),
            PRIMARY KEY (kind, request_key),
            CHECK ((lease_token IS NULL) = (lease_expires_at IS NULL)),
            CHECK (lease_token IS NULL OR next_attempt_at IS NOT NULL),
            CHECK ((analysis_budget_wait_usd IS NULL) = (analysis_budget_wait_key IS NULL))
        );

        CREATE INDEX enrichment_request_due_idx
            ON knowledge.enrichment_request (kind, priority DESC, next_attempt_at, request_key)
            WHERE next_attempt_at IS NOT NULL;

        CREATE INDEX enrichment_documentary_input_idx
            ON knowledge.enrichment_request (kind, request_key)
            WHERE documentary_input IS NOT NULL;

        CREATE FUNCTION knowledge.clear_stale_enrichment_continuation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            NEW.continuation := NULL;
            RETURN NEW;
        END;
        $$;

        CREATE TRIGGER clear_stale_enrichment_continuation
            BEFORE UPDATE OF input_revision, documentary_generation ON knowledge.enrichment_request
            FOR EACH ROW
            WHEN (NEW.continuation IS NOT NULL AND
                  (OLD.input_revision, OLD.documentary_generation) IS DISTINCT FROM
                  (NEW.input_revision, NEW.documentary_generation))
            EXECUTE FUNCTION knowledge.clear_stale_enrichment_continuation();

        CREATE FUNCTION knowledge.clear_stale_enrichment_admission() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            NEW.admission_event_id := NULL;
            RETURN NEW;
        END;
        $$;

        CREATE TRIGGER clear_stale_enrichment_admission
            BEFORE UPDATE OF input_revision, documentary_generation, priority ON knowledge.enrichment_request
            FOR EACH ROW
            WHEN (OLD.admission_event_id IS NOT NULL AND NEW.admission_event_id = OLD.admission_event_id AND
                  (OLD.input_revision, OLD.documentary_generation, OLD.priority) IS DISTINCT FROM
                  (NEW.input_revision, NEW.documentary_generation, NEW.priority))
            EXECUTE FUNCTION knowledge.clear_stale_enrichment_admission();
    END IF;

    IF to_regclass('knowledge.document_analysis_daily_budget') IS NULL THEN
        CREATE TABLE knowledge.document_analysis_daily_budget (
            budget_day date PRIMARY KEY,
            reserved_usd numeric NOT NULL DEFAULT 0 CHECK (reserved_usd >= 0),
            settled_usd numeric NOT NULL DEFAULT 0 CHECK (settled_usd >= 0)
        );
    END IF;

    IF to_regclass('knowledge.document_analysis_attempt') IS NULL THEN
        CREATE TABLE knowledge.document_analysis_attempt (
            id uuid PRIMARY KEY,
            reuse_key text NOT NULL CHECK (reuse_key ~ '^[0-9a-f]{64}$'),
            model text NOT NULL CHECK (model <> ''),
            contract_version text NOT NULL CHECK (contract_version <> ''),
            prompt_version text NOT NULL CHECK (prompt_version <> ''),
            schema_version text NOT NULL CHECK (schema_version <> ''),
            pricing_version text NOT NULL CHECK (pricing_version <> ''),
            request_sha256 text NOT NULL CHECK (request_sha256 ~ '^[0-9a-f]{64}$'),
            request_json text CHECK (request_json <> ''),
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
            validation_reason text,
            payload_redacted_at timestamptz,
            CHECK (status NOT IN ('submission_started', 'outcome_unknown') OR settled_cost_usd IS NULL),
            CHECK ((request_json IS NULL) = (payload_redacted_at IS NOT NULL)),
            CHECK ((validation_outcome IS NULL) = (validated_at IS NULL)),
            CHECK ((response_json IS NOT NULL) = (status = 'response_received' AND payload_redacted_at IS NULL))
        );

        CREATE UNIQUE INDEX document_analysis_selected_attempt
            ON knowledge.document_analysis_attempt (reuse_key)
            WHERE status IN ('submission_started', 'outcome_unknown', 'response_received');

        CREATE UNIQUE INDEX document_analysis_permanent_failure
            ON knowledge.document_analysis_attempt (reuse_key, request_sha256)
            WHERE status = 'permanent_failure';
    END IF;
END;
$migration$;
