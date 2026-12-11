ALTER TABLE knowledge.identity_resolution_deferral
    ADD COLUMN regional_block_value text,
    ADD COLUMN regional_competition_scope text;

CREATE UNIQUE INDEX identity_resolution_open_regional_deferral_idx
    ON knowledge.identity_resolution_deferral (regional_block_value, regional_competition_scope)
    WHERE closed_at IS NULL AND regional_block_value IS NOT NULL;

CREATE FUNCTION knowledge.regional_mandate_overflow_witness(requested_block text, requested_scope text)
RETURNS TABLE (observation_id bigint, person_id uuid, normalized_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
BEGIN
    IF (
        SELECT count(*) FROM (
            SELECT 1 FROM (VALUES ('reference'), ('mention')) AS role(value)
            CROSS JOIN LATERAL (
                SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                    = ('public', 'regional-mandate', role.value, requested_block)
                LIMIT 21
            ) AS indexed
            LIMIT 21
        ) AS budget_probe
    ) <= 20 THEN
        RETURN;
    END IF;

    -- Store a scope-local mention. It can start an overflowing reverse lookup
    -- or participate in an overflowing forward lookup from a shared reference.
    RETURN QUERY
    SELECT witness.observation_id, witness.person_id, witness.person_name
    FROM (
        SELECT CASE WHEN entry.block_kind = 'mention' THEN proof.observation_id
                    ELSE peers.first_mention END AS observation_id
        FROM (VALUES ('reference'), ('mention')) AS role(value)
        JOIN knowledge.reconciliation_candidate_evidence AS entry
          ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
           = ('public', 'regional-mandate', role.value, requested_block)
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        CROSS JOIN LATERAL (
            SELECT min(peer.observation_id) AS first_mention
            FROM knowledge.regional_mandate_shortlist(proof.observation_id, requested_block,
                CASE WHEN entry.block_kind = 'reference' THEN requested_scope END) AS peer
            HAVING count(DISTINCT peer.representative_id) > 20
        ) AS peers
        WHERE (proof.affiliation_identity_role, proof.person_id::text) = (entry.block_kind, entry.representative)
          AND (entry.block_kind = 'reference' OR proof.competition_scope = requested_scope)
        LIMIT 1
    ) AS saturated
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(saturated.observation_id) AS witness;
END;
$$;

-- The caller maintains the regional index and holds the identity lock in the same transaction.
CREATE FUNCTION knowledge.refresh_regional_mandate_deferrals(
    changed_blocks text[], removed_blocks text[], scoped_changes jsonb DEFAULT NULL)
RETURNS SETOF uuid LANGUAGE sql VOLATILE SET jit = off AS $$
    WITH affected_blocks AS MATERIALIZED (
        SELECT block_value, bool_or(has_removal) AS has_removal
        FROM (
            SELECT unnest(changed_blocks) AS block_value, false AS has_removal
            UNION ALL
            SELECT unnest(removed_blocks), true
        ) AS changed
        GROUP BY block_value
    ), requested_scopes AS MATERIALIZED (
        SELECT block_value, competition_scope, bool_or(has_removal) AS has_removal
        FROM (
            SELECT * FROM jsonb_to_recordset(scoped_changes)
                AS change(block_value text, competition_scope text, has_removal boolean)
            UNION ALL
            SELECT affected.block_value, jsonb_build_array(batch.source, batch.publication_scope)::text,
                   affected.has_removal
            FROM affected_blocks AS affected
            JOIN knowledge.reconciliation_candidate_evidence AS mention
              ON (mention.visibility_scope, mention.target_kind, mention.block_kind, mention.block_value)
               = ('public', 'regional-mandate', 'mention', affected.block_value)
            JOIN ingestion.position_observation AS position ON position.observation_id = mention.observation_id
            JOIN ingestion.batch AS batch ON batch.id = position.batch_id
            UNION ALL
            SELECT affected.block_value, report.regional_competition_scope, true
            FROM affected_blocks AS affected
            JOIN knowledge.identity_resolution_deferral AS report ON report.regional_block_value = affected.block_value
            WHERE affected.has_removal AND report.closed_at IS NULL AND report.regional_block_value IS NOT NULL
        ) AS requested
        GROUP BY block_value, competition_scope
    ), due AS MATERIALIZED (
        SELECT requested.*, report.id AS open_id, report.claim_observation_id AS previous_witness
        FROM requested_scopes AS requested
        LEFT JOIN knowledge.identity_resolution_deferral AS report
          ON (report.regional_block_value, report.regional_competition_scope) =
             (requested.block_value, requested.competition_scope) AND report.closed_at IS NULL
        WHERE requested.has_removal OR report.id IS NULL
    ), checked AS MATERIALIZED (
        SELECT due.*, witness.*
        FROM due
        LEFT JOIN LATERAL knowledge.regional_mandate_overflow_witness(due.block_value, due.competition_scope) AS witness ON true
    ), closed AS (
        UPDATE knowledge.identity_resolution_deferral AS report SET closed_at = clock_timestamp()
        FROM checked
        WHERE report.id = checked.open_id AND checked.observation_id IS NULL
        RETURNING checked.block_value, checked.competition_scope
    ), witness_changed AS (
        UPDATE knowledge.identity_resolution_deferral AS report
        SET claimant_id = checked.person_id, claim_observation_id = checked.observation_id, normalized_name = checked.normalized_name
        FROM checked
        WHERE report.id = checked.open_id AND checked.observation_id IS NOT NULL
          AND checked.observation_id <> checked.previous_witness
    ), opened AS (
        INSERT INTO knowledge.identity_resolution_deferral (
            claimant_id, claim_observation_id, normalized_name, method, rule_version, reason, candidate_budget,
            regional_block_value, regional_competition_scope
        )
        SELECT person_id, observation_id, normalized_name, 'official_position_affiliation', 1, 'regional_candidate_budget', 20,
               block_value, competition_scope
        FROM checked
        WHERE open_id IS NULL AND observation_id IS NOT NULL
        RETURNING regional_block_value AS block_value, regional_competition_scope AS competition_scope
    ), toggled AS (
        SELECT block_value, competition_scope FROM opened
        UNION ALL
        SELECT block_value, competition_scope FROM closed
    )
    SELECT DISTINCT proof.person_id
    FROM closed
    JOIN knowledge.reconciliation_candidate_evidence AS reference
      ON (reference.visibility_scope, reference.target_kind, reference.block_kind, reference.block_value)
       = ('public', 'regional-mandate', 'reference', closed.block_value)
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(reference.observation_id) AS proof
    WHERE (proof.affiliation_identity_role, proof.person_id::text) = (reference.block_kind, reference.representative)
      AND EXISTS (
        SELECT FROM knowledge.regional_mandate_shortlist(reference.observation_id, closed.block_value, closed.competition_scope)
    )
    UNION
    SELECT candidate.claimant_id
    FROM toggled
    CROSS JOIN (VALUES ('mention'), ('reference')) AS role(value)
    JOIN knowledge.reconciliation_candidate_evidence AS entry
      ON (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'regional-mandate', role.value)
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
    JOIN knowledge.identity_candidate AS candidate ON (
        (role.value = 'reference' AND (
            (candidate.claimant_id, candidate.competition_scope) = (proof.person_id, toggled.competition_scope)
            OR candidate.subject_id = proof.person_id))
        OR (role.value = 'mention' AND proof.competition_scope = toggled.competition_scope
            AND proof.person_id IN (candidate.claimant_id, candidate.subject_id))
    )
    WHERE entry.block_value = toggled.block_value
      AND (proof.affiliation_identity_role, proof.person_id::text) = (entry.block_kind, entry.representative)
      AND (candidate.method, candidate.rule_version) = ('official_position_affiliation', 1)
      AND candidate.state IN ('eligible', 'confirmed', 'ambiguous')
      AND EXISTS (
          SELECT FROM knowledge.regional_mandate_shortlist(proof.observation_id, toggled.block_value,
              CASE WHEN role.value = 'reference' THEN toggled.competition_scope END)
      );
$$;
