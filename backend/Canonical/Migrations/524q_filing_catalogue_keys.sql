-- A reference is local to the directory edition. Its pair of keys is the
-- same one used by filing_entry, the evidence ledger and withdrawal aliases.
ALTER TABLE ingestion.filing_check
    DROP CONSTRAINT filing_check_pkey,
    ADD PRIMARY KEY (index_document_id, reference_id);

-- Two catalogues can independently cite the same statement for one
-- decision. Pre-index receipts keep their original, nullable index number.
ALTER TABLE knowledge.filing_identity_evidence
    DROP CONSTRAINT hatvp_parliament_decision_evidence_pkey,
    ADD UNIQUE NULLS NOT DISTINCT
        (transition_id, index_document_id, reference_id, declaration_observation_id, xml_document_id);

-- Keep a catalogue-wide change and any pre-migration work pending. An
-- acknowledgement from an older sweep cannot consume a new delivery.
ALTER TABLE knowledge.filing_recheck
    DROP CONSTRAINT filing_recheck_pkey,
    ADD COLUMN index_document_id bigint,
    ADD UNIQUE NULLS NOT DISTINCT (index_document_id, reference_id);

CREATE OR REPLACE FUNCTION knowledge.queue_filing_check() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    edition bigint;
    key text := '';
BEGIN
    IF TG_ARGV[0] = 'reference' THEN
        edition := NEW.index_document_id;
        key := NEW.reference_id;
    END IF;
    INSERT INTO knowledge.filing_recheck AS pending (index_document_id, reference_id, collection_origin)
    VALUES (edition, key, nullif(current_setting('demotrack.proof_collection_origin', true), ''))
    ON CONFLICT (index_document_id, reference_id) DO UPDATE SET collection_origin =
        CASE WHEN pending.collection_origin = EXCLUDED.collection_origin THEN EXCLUDED.collection_origin END;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.pending_declaration_checks() RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_object_agg(jsonb_build_array(index_document_id, reference_id)::text, xmin::text)
    FROM knowledge.filing_recheck;
$$;
CREATE OR REPLACE FUNCTION knowledge.complete_declaration_checks(snapshot jsonb) RETURNS void
LANGUAGE sql STRICT AS $$
    DELETE FROM knowledge.filing_recheck
    WHERE snapshot ->> jsonb_build_array(index_document_id, reference_id)::text = xmin::text;
$$;

-- The original collector replaces one check as its directory advances.
-- Only move that collector's edition, leaving other directories untouched.
CREATE OR REPLACE FUNCTION ingestion.read_hatvp_check() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND NEW.last_index_id IS DISTINCT FROM OLD.last_index_id THEN
        DELETE FROM ingestion.filing_check WHERE (index_document_id, reference_id) = (OLD.last_index_id, OLD.id);
    END IF;
    INSERT INTO ingestion.filing_check AS current
    VALUES (NEW.id, NEW.last_index_id, NEW.active_since, NEW.xml_document_id, NEW.proved_at, NEW.valid_until)
    ON CONFLICT (index_document_id, reference_id) DO UPDATE SET
        active_since = EXCLUDED.active_since, document_id = EXCLUDED.document_id,
        proved_at = EXCLUDED.proved_at, valid_until = EXCLUDED.valid_until
    WHERE current.* IS DISTINCT FROM EXCLUDED.*;
    RETURN NEW;
END;
$$;
