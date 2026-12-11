CREATE FUNCTION knowledge.initialize_regional_mandate_deferrals()
RETURNS bigint LANGUAGE plpgsql VOLATILE SET jit = off SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    newly_queued bigint;
BEGIN
    IF current_setting('demotrack.qualification_regional_index', true) IS DISTINCT FROM 'on' THEN
        RETURN 0;
    END IF;

    PERFORM pg_advisory_xact_lock(501794120947239668);

    -- Check the indexed stock and reports from earlier runs, including scopes retired in historical mode.
    INSERT INTO knowledge.official_affiliation_recheck (claimant_id)
    SELECT claimant_id
    FROM knowledge.refresh_regional_mandate_deferrals(
        changed_blocks => ARRAY(
            SELECT DISTINCT block_value
            FROM knowledge.reconciliation_candidate_evidence
            WHERE (visibility_scope, target_kind, block_kind) = ('public', 'regional-mandate', 'mention')
        ),
        removed_blocks => ARRAY(
            SELECT DISTINCT regional_block_value
            FROM knowledge.identity_resolution_deferral
            WHERE closed_at IS NULL AND regional_block_value IS NOT NULL
        )
    ) AS affected(claimant_id)
    ON CONFLICT (claimant_id) DO NOTHING;

    GET DIAGNOSTICS newly_queued = ROW_COUNT;
    RETURN newly_queued;
END;
$$;
