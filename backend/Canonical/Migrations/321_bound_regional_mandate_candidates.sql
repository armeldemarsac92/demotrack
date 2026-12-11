CREATE INDEX reconciliation_regional_person_idx ON knowledge.reconciliation_candidate_evidence
    (block_kind, representative, block_value, observation_id)
    WHERE visibility_scope = 'public' AND target_kind = 'regional-mandate';

CREATE FUNCTION knowledge.regional_mandate_shortlist(
    endpoint_id bigint, requested_block text, peer_competition_scope text DEFAULT NULL)
RETURNS TABLE (person_id uuid, representative_id uuid, observation_id bigint)
LANGUAGE plpgsql STABLE SET jit = off AS $$
DECLARE
    endpoint knowledge.official_affiliation_matching_input;
    hit record;
    seen uuid[] := '{}';
    last_person text := '';
    other_role text;
    anchor_may_cycle boolean;
BEGIN
    SELECT * INTO endpoint FROM knowledge.official_public_affiliation_by_id(endpoint_id);
    IF NOT FOUND OR NOT endpoint.elected_mandate OR requested_block IS NULL OR requested_block IS DISTINCT FROM
        knowledge.regional_mandate_block(endpoint.name_key, endpoint.institution_key,
            endpoint.normalized_title, endpoint.mandate_start)
    THEN
        RETURN;
    END IF;

    other_role := CASE endpoint.affiliation_identity_role WHEN 'reference' THEN 'mention' ELSE 'reference' END;
    LOOP
        SELECT entry.representative, proof.person_id, proof.observation_id
        INTO hit
        FROM knowledge.reconciliation_candidate_evidence AS entry
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
              = ('public', 'regional-mandate', other_role, requested_block)
          AND entry.representative > last_person COLLATE "C"
          AND proof.elected_mandate AND proof.affiliation_identity_role = other_role
          AND proof.person_id::text = entry.representative
          AND (proof.name_key, proof.institution_key, proof.normalized_title, proof.mandate_start) =
              (endpoint.name_key, endpoint.institution_key, endpoint.normalized_title, endpoint.mandate_start)
          AND proof.source <> endpoint.source AND proof.person_id <> endpoint.person_id
          AND proof.document_sha256 <> endpoint.document_sha256
          AND (peer_competition_scope IS NULL OR proof.competition_scope = peer_competition_scope)
        ORDER BY entry.representative, entry.observation_id
        LIMIT 1;
        EXIT WHEN NOT FOUND;

        -- Seek past this person's other attestations in the same block.
        last_person := hit.representative;
        person_id := hit.person_id;
        observation_id := hit.observation_id;
        SELECT canonical_id, can_form_cycle INTO representative_id, anchor_may_cycle
        FROM knowledge.identity_publication_anchor WHERE alias_id = hit.person_id;
        IF NOT FOUND THEN
            representative_id := hit.person_id;
        ELSIF representative_id IS NULL OR anchor_may_cycle THEN
            representative_id := read_model.identity_anchor(hit.person_id);
        END IF;
        IF representative_id <> hit.person_id
           AND NOT read_model.dated_position_has_independent_identity(representative_id, hit.person_id)
        THEN
            representative_id := hit.person_id;
        END IF;
        RETURN NEXT;

        IF NOT representative_id = ANY(seen) THEN
            seen := array_append(seen, representative_id);
            EXIT WHEN cardinality(seen) = 21;
        END IF;
    END LOOP;
END;
$$;

CREATE FUNCTION knowledge.regional_mandate_candidate_pairs(scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH indexed_mentions AS MATERIALIZED (
        SELECT entry.observation_id, entry.block_value
        FROM knowledge.reconciliation_candidate_evidence AS entry
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'regional-mandate', 'mention')
          AND (aliases IS NULL OR entry.representative = ANY(aliases::text[]))
          AND (claimants IS NULL OR EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence AS reference
              WHERE (reference.visibility_scope, reference.target_kind, reference.block_kind, reference.block_value)
                  = ('public', 'regional-mandate', 'reference', entry.block_value)
                AND reference.representative = ANY(claimants::text[])
          ))
    ), mentions AS MATERIALIZED (
        SELECT proof.*, entry.block_value
        FROM indexed_mentions AS entry
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        WHERE scope_key IS NULL OR proof.publication_scope = scope_key
    ), requested_scopes AS (
        SELECT DISTINCT block_value, competition_scope FROM mentions
    ), ready_scopes AS MATERIALIZED (
        SELECT requested.*
        FROM requested_scopes AS requested
        -- Withhold a competing scope as a whole. Removing only its saturated
        -- pair could let a less contested alternative appear unique.
        WHERE CASE WHEN (
            SELECT count(*) FROM (
                SELECT 1 FROM (VALUES ('reference'), ('mention')) AS role(value)
                CROSS JOIN LATERAL (
                    SELECT FROM knowledge.reconciliation_candidate_evidence AS entry
                    WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
                        = ('public', 'regional-mandate', role.value, requested.block_value)
                    LIMIT 21
                ) AS indexed
                LIMIT 21
            ) AS budget_probe
        ) <= 20 THEN true ELSE NOT EXISTS (
            SELECT FROM (VALUES ('reference'), ('mention')) AS role(value)
            JOIN knowledge.reconciliation_candidate_evidence AS entry
              ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
               = ('public', 'regional-mandate', role.value, requested.block_value)
            CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
            WHERE (entry.block_kind = 'reference' OR proof.competition_scope = requested.competition_scope)
              AND (SELECT count(DISTINCT candidate.representative_id)
                   FROM knowledge.regional_mandate_shortlist(proof.observation_id, requested.block_value,
                       CASE WHEN entry.block_kind = 'reference' THEN requested.competition_scope END) AS candidate) > 20
        ) END
    )
    SELECT reference.person_id, mention.person_id, reference.observation_id, mention.observation_id,
           mention.competition_scope
    FROM mentions AS mention
    JOIN ready_scopes AS ready USING (block_value, competition_scope)
    CROSS JOIN LATERAL (
        SELECT observation_id, representative FROM knowledge.reconciliation_candidate_evidence AS entry
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
              = ('public', 'regional-mandate', 'reference', mention.block_value)
          AND (claimants IS NULL OR entry.representative = ANY(claimants::text[]))
        OFFSET 0
    ) AS selected
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(selected.observation_id) AS reference
    WHERE reference.elected_mandate AND reference.affiliation_identity_role = 'reference'
      AND reference.person_id::text = selected.representative
      AND (reference.name_key, reference.institution_key, reference.normalized_title, reference.mandate_start) =
          (mention.name_key, mention.institution_key, mention.normalized_title, mention.mandate_start)
      AND reference.source <> mention.source AND reference.person_id <> mention.person_id
      AND reference.document_sha256 <> mention.document_sha256;
$$;
