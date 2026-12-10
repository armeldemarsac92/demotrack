ALTER TABLE knowledge.hatvp_parliament_recheck
    ADD COLUMN collection_origin text CHECK (collection_origin IN ('scheduled_collection', 'manual_import'));

CREATE OR REPLACE FUNCTION knowledge.queue_hatvp_parliament_reference() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO knowledge.hatvp_parliament_recheck AS pending (reference_id, collection_origin)
    VALUES (NEW.id, nullif(current_setting('demotrack.hatvp_proof_input_origin', true), ''))
    ON CONFLICT (reference_id) DO UPDATE SET collection_origin = CASE
        WHEN pending.collection_origin = EXCLUDED.collection_origin THEN EXCLUDED.collection_origin
    END;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.queue_hatvp_parliament_catalogue() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' OR OLD.document_id IS DISTINCT FROM NEW.document_id THEN
        INSERT INTO knowledge.hatvp_parliament_recheck AS pending (reference_id, collection_origin)
        VALUES (NULL, nullif(current_setting('demotrack.hatvp_proof_input_origin', true), ''))
        ON CONFLICT (reference_id) DO UPDATE SET collection_origin = CASE
            WHEN pending.collection_origin = EXCLUDED.collection_origin THEN EXCLUDED.collection_origin
            -- The initial reconciliation on an empty database has no proof to attribute.
            WHEN pending.collection_origin IS NULL AND TG_OP = 'INSERT'
                AND NOT EXISTS (SELECT FROM ingestion.hatvp_parliament_xml_proof) THEN EXCLUDED.collection_origin
        END;
    END IF;
    RETURN NEW;
END;
$$;

ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN proof_collection_origin text CHECK (proof_collection_origin IN ('scheduled_collection', 'manual_import'));

ALTER TABLE knowledge.identity_resolution_transition
    ALTER COLUMN proof_collection_origin SET DEFAULT nullif(current_setting('demotrack.proof_collection_origin', true), '');

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_origin_check,
    ADD CONSTRAINT identity_resolution_transition_origin_check CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck',
        'rebuild_repair', 'identity_exclusion', 'manual_proof_publication'
    ));

ALTER TABLE events.reconciled_fact_transition
    DROP CONSTRAINT reconciled_fact_transition_origin_check,
    ADD CONSTRAINT reconciled_fact_transition_origin_check CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck', 'rebuild_repair',
        'identity_exclusion', 'database_reconciliation', 'manual_proof_publication'
    ));
