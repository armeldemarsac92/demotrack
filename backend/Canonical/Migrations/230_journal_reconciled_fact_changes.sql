-- The withdrawal and resolver locks can be taken in either order by
-- existing clients. Release the first lock if the second is busy.
DO $$
DECLARE
    deadline timestamptz := clock_timestamp() + interval '60 seconds';
BEGIN
    LOOP
        BEGIN
            LOCK TABLE ingestion.withdrawal IN SHARE ROW EXCLUSIVE MODE NOWAIT;
            IF NOT pg_try_advisory_xact_lock(501794120947239668) THEN
                RAISE lock_not_available;
            END IF;
            EXIT;
        EXCEPTION WHEN lock_not_available THEN
            IF clock_timestamp() >= deadline THEN
                RAISE;
            END IF;
        END;
        PERFORM pg_sleep(0.1);
    END LOOP;
END;
$$;

CREATE TABLE events.reconciled_fact_transition (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    transaction_id uuid NOT NULL,
    fact_kind text NOT NULL CHECK (fact_kind IN ('appointment_support', 'corroborated_cabinet_period')),
    fact_id bigint NOT NULL,
    previous_evidence jsonb NOT NULL CHECK (jsonb_typeof(previous_evidence) = 'array'),
    current_evidence jsonb NOT NULL CHECK (jsonb_typeof(current_evidence) = 'array'),
    change_kind text GENERATED ALWAYS AS (
        CASE WHEN previous_evidence = '[]'::jsonb THEN 'created'
             WHEN current_evidence = '[]'::jsonb THEN 'revoked'
             ELSE 'changed' END
    ) STORED,
    origin text NOT NULL CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck', 'rebuild_repair',
        'identity_exclusion', 'database_reconciliation'
    )),
    source_event_id uuid REFERENCES events.event_journal (event_id),
    withdrawal_source text,
    withdrawal_scope text,
    withdrawal_key text,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (transaction_id, fact_kind, fact_id),
    FOREIGN KEY (withdrawal_source, withdrawal_scope, withdrawal_key)
        REFERENCES ingestion.withdrawal (source, scope, external_id) MATCH FULL,
    CHECK (source_event_id IS NULL OR withdrawal_source IS NULL)
);

CREATE INDEX reconciled_fact_transition_history_idx
    ON events.reconciled_fact_transition (fact_kind, fact_id, id);

-- A write on this key serializes evidence edits, even when two writers
-- change different members. Under repeatable read, a stale writer must retry.
CREATE TABLE events.reconciled_fact_writer (
    fact_kind text NOT NULL,
    fact_id bigint NOT NULL,
    transaction_id uuid NOT NULL,
    PRIMARY KEY (fact_kind, fact_id)
);

CREATE FUNCTION events.reconciled_evidence_snapshot(requested_kind text, requested_fact_id bigint)
RETURNS jsonb LANGUAGE sql STABLE AS $$
    SELECT coalesce(
        CASE requested_kind
            WHEN 'appointment_support' THEN (
                SELECT jsonb_agg(jsonb_build_object(
                    'supporting_observation_id', proof.supporting_observation_id,
                    'effective_on', to_char(proof.effective_on, 'YYYY-MM-DD'),
                    'method', proof.identity_method, 'rule_version', proof.identity_rule_version
                ) ORDER BY proof.supporting_observation_id)
                FROM knowledge.position_fact_evidence AS proof
                WHERE proof.position_observation_id = requested_fact_id AND proof.kind = 'appointment'
            )
            WHEN 'corroborated_cabinet_period' THEN (
                SELECT jsonb_agg(jsonb_build_object(
                    'position_observation_id', member.position_observation_id, 'appointment_id', member.appointment_id,
                    'person_id', member.person_id, 'anchor_id', member.anchor_id
                ) ORDER BY member.position_observation_id)
                FROM read_model.cabinet_position_corroboration AS member WHERE member.fact_id = requested_fact_id
            )
        END, '[]'::jsonb);
$$;

-- Capture the first evidence set before any physical change, including a
-- foreign-key cascade. Defer the comparison until the transaction settles.
-- Keeping the baseline also permits an early SET CONSTRAINTS followed by
-- further edits without losing the original evidence set.
CREATE FUNCTION events.track_reconciled_fact_changes() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    transaction_key uuid;
    old_fact_id bigint;
    new_fact_id bigint;
    affected_id bigint;
    baseline jsonb;
    current_evidence jsonb;
    event_id uuid;
    source_key text;
    scope_key text;
    withdrawal_key text;
    change_origin text;
BEGIN
    IF TG_OP <> 'INSERT' THEN
        old_fact_id := (to_jsonb(OLD)->>TG_ARGV[1])::bigint;
    END IF;
    IF TG_OP <> 'DELETE' THEN
        new_fact_id := (to_jsonb(NEW)->>TG_ARGV[1])::bigint;
    END IF;

    IF TG_WHEN = 'BEFORE' THEN
        IF to_regclass('pg_temp.reconciled_fact_baseline') IS NULL THEN
            CREATE TEMP TABLE reconciled_fact_baseline (
                fact_kind text NOT NULL, fact_id bigint NOT NULL, evidence jsonb NOT NULL,
                pending boolean NOT NULL DEFAULT true, PRIMARY KEY (fact_kind, fact_id)
            ) ON COMMIT DROP;
            PERFORM set_config('demotrack.fact_transaction_id', gen_random_uuid()::text, true);
        END IF;
    END IF;

    transaction_key := current_setting('demotrack.fact_transaction_id')::uuid;
    IF TG_WHEN = 'AFTER' THEN
        event_id := nullif(current_setting('demotrack.projection_event_id', true), '')::uuid;
        IF event_id IS NULL THEN
            source_key := nullif(current_setting('demotrack.withdrawal_source', true), '');
            scope_key := nullif(current_setting('demotrack.withdrawal_scope', true), '');
            withdrawal_key := nullif(current_setting('demotrack.withdrawal_key', true), '');
        END IF;
        change_origin := CASE WHEN event_id IS NOT NULL THEN
                coalesce(nullif(current_setting('demotrack.fact_origin', true), ''), 'observation_batch')
            WHEN source_key IS NOT NULL THEN 'withdrawal'
            ELSE coalesce(nullif(current_setting('demotrack.fact_origin', true), ''), 'database_reconciliation')
            END;
    END IF;

    FOR affected_id IN SELECT old_fact_id WHERE old_fact_id IS NOT NULL
                       UNION SELECT new_fact_id WHERE new_fact_id IS NOT NULL
                       ORDER BY 1
    LOOP
        IF TG_WHEN = 'BEFORE' THEN
            UPDATE pg_temp.reconciled_fact_baseline SET pending = true
            WHERE (fact_kind, fact_id) = (TG_ARGV[0], affected_id);
            IF NOT FOUND THEN
                INSERT INTO events.reconciled_fact_writer (fact_kind, fact_id, transaction_id)
                VALUES (TG_ARGV[0], affected_id, transaction_key)
                ON CONFLICT (fact_kind, fact_id) DO UPDATE SET transaction_id = EXCLUDED.transaction_id;

                INSERT INTO pg_temp.reconciled_fact_baseline (fact_kind, fact_id, evidence)
                VALUES (TG_ARGV[0], affected_id, events.reconciled_evidence_snapshot(TG_ARGV[0], affected_id));
            END IF;
        ELSE
            UPDATE pg_temp.reconciled_fact_baseline SET pending = false
            WHERE (fact_kind, fact_id) = (TG_ARGV[0], affected_id) AND pending
            RETURNING evidence INTO baseline;
            IF NOT FOUND THEN
                CONTINUE;
            END IF;

            current_evidence := events.reconciled_evidence_snapshot(TG_ARGV[0], affected_id);
            IF baseline = current_evidence THEN
                DELETE FROM events.reconciled_fact_transition
                WHERE (transaction_id, fact_kind, fact_id) = (transaction_key, TG_ARGV[0], affected_id);
            ELSE
                INSERT INTO events.reconciled_fact_transition (
                    transaction_id, fact_kind, fact_id, previous_evidence, current_evidence,
                    origin, source_event_id, withdrawal_source, withdrawal_scope, withdrawal_key
                )
                VALUES (transaction_key, TG_ARGV[0], affected_id, baseline, current_evidence,
                    change_origin, event_id, source_key, scope_key, withdrawal_key)
                ON CONFLICT (transaction_id, fact_kind, fact_id) DO UPDATE
                SET current_evidence = EXCLUDED.current_evidence, origin = EXCLUDED.origin,
                    source_event_id = EXCLUDED.source_event_id, withdrawal_source = EXCLUDED.withdrawal_source,
                    withdrawal_scope = EXCLUDED.withdrawal_scope, withdrawal_key = EXCLUDED.withdrawal_key;
            END IF;
        END IF;
    END LOOP;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER capture_appointment_evidence_before_write
BEFORE INSERT OR UPDATE OR DELETE ON knowledge.position_fact_evidence FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('appointment_support', 'position_observation_id');

CREATE CONSTRAINT TRIGGER journal_appointment_evidence_after_write
AFTER INSERT OR UPDATE OR DELETE ON knowledge.position_fact_evidence DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('appointment_support', 'position_observation_id');

CREATE TRIGGER capture_cabinet_period_before_write
BEFORE INSERT OR UPDATE OR DELETE ON read_model.cabinet_position_corroboration FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('corroborated_cabinet_period', 'fact_id');

CREATE CONSTRAINT TRIGGER journal_cabinet_period_after_write
AFTER INSERT OR UPDATE OR DELETE ON read_model.cabinet_position_corroboration DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('corroborated_cabinet_period', 'fact_id');

-- A preceding worker writes its receipt at the end of the projection. Use
-- the same event for facts produced by either version during an update.
CREATE FUNCTION events.capture_fact_projection_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.consumer_name = 'canonical_identity' THEN
        PERFORM set_config('demotrack.projection_event_id', NEW.event_id::text, true);
        UPDATE events.reconciled_fact_transition
        SET origin = coalesce(nullif(current_setting('demotrack.fact_origin', true), ''), 'observation_batch'),
            source_event_id = NEW.event_id, withdrawal_source = NULL, withdrawal_scope = NULL, withdrawal_key = NULL
        WHERE transaction_id = nullif(current_setting('demotrack.fact_transaction_id', true), '')::uuid;
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER capture_fact_projection_receipt AFTER INSERT ON events.consumer_receipts
FOR EACH ROW EXECUTE FUNCTION events.capture_fact_projection_receipt();

-- Successor keys can add withdrawal rows in the same transaction. The first
-- row is the operator's requested key and supplies the cause for the facts.
CREATE FUNCTION events.capture_fact_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF nullif(current_setting('demotrack.withdrawal_source', true), '') IS NULL THEN
        PERFORM set_config('demotrack.withdrawal_source', NEW.source, true),
                set_config('demotrack.withdrawal_scope', NEW.scope, true),
                set_config('demotrack.withdrawal_key', NEW.external_id, true);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER capture_fact_withdrawal AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW EXECUTE FUNCTION events.capture_fact_withdrawal();
