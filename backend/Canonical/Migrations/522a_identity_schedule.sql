-- The projected generation can advance without an additional receipt.
-- An exclusion and its later restoration are separate input changes.
CREATE FUNCTION knowledge.identity_review_inputs(consumer text) RETURNS bigint LANGUAGE sql STABLE STRICT AS $$
    SELECT (SELECT count(*) + coalesce(sum(applied_projection_generation), 0)::bigint
            FROM events.consumer_receipts WHERE consumer_name = consumer)
         + (SELECT count(*) FROM ingestion.withdrawal)
         + (SELECT count(*) + count(restored_at) FROM knowledge.identity_exclusion);
$$;

-- A local proof check also runs when network synchronisation is off.
-- The two entry points claim the same row for the same work.
CREATE TABLE knowledge.identity_reconciliation_progress (
    local_proofs boolean PRIMARY KEY,
    inputs bigint,
    next_run_at timestamptz NOT NULL DEFAULT '-infinity',
    started_at timestamptz,
    phase text NOT NULL CHECK (phase IN ('Declarations', 'Identifiers', 'Assignments', 'Holders', 'Careers')),
    last_key text,
    changed boolean NOT NULL DEFAULT false,
    provider_sources integer NOT NULL DEFAULT 0,
    offices integer NOT NULL DEFAULT 0,
    holder_names integer NOT NULL DEFAULT 0,
    pending jsonb,
    CHECK (local_proofs = (phase = 'Declarations'))
);
INSERT INTO knowledge.identity_reconciliation_progress (local_proofs, phase)
VALUES (true, 'Declarations'), (false, 'Identifiers');

-- Restored databases may still contain previously queued publications.
-- A later delivery of the same reference must survive an older pass.
CREATE FUNCTION knowledge.pending_declaration_checks() RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
BEGIN
    IF to_regclass('knowledge.hatvp_parliament_recheck') IS NOT NULL THEN
        RETURN (SELECT jsonb_object_agg(reference_id, xmin::text) FROM knowledge.hatvp_parliament_recheck);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION knowledge.complete_declaration_checks(snapshot jsonb) RETURNS void LANGUAGE plpgsql STRICT AS $$
BEGIN
    IF to_regclass('knowledge.hatvp_parliament_recheck') IS NOT NULL THEN
        DELETE FROM knowledge.hatvp_parliament_recheck WHERE snapshot ->> reference_id = xmin::text;
    END IF;
END;
$$;

CREATE VIEW knowledge.declaration_review_window AS
    SELECT EXISTS (SELECT FROM ingestion.hatvp_parliament_index) AS active;
CREATE FUNCTION knowledge.next_declaration_expiry(started timestamptz)
RETURNS timestamptz LANGUAGE sql STABLE STRICT AS $$
    SELECT min(valid_until) FROM ingestion.hatvp_parliament_reference WHERE valid_until > started;
$$;
