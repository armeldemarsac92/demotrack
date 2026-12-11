CREATE FUNCTION knowledge.identity_resolution_has_unenumerated_competitor(
    method_key text, version integer, selected_claimant uuid, selected_subject uuid, selected_scope text)
RETURNS boolean LANGUAGE plpgsql STABLE SET jit = off AS $$
BEGIN
    IF current_setting('demotrack.qualification_regional_index', true) IS DISTINCT FROM 'on' THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT FROM (VALUES
            ('reference', selected_claimant), ('reference', selected_subject),
            ('mention', selected_claimant), ('mention', selected_subject)
        ) AS endpoint(role, person)
        JOIN knowledge.reconciliation_candidate_evidence AS entry
          ON (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.representative) =
             ('public', 'regional-mandate', endpoint.role, endpoint.person::text)
        JOIN knowledge.identity_resolution_deferral AS report ON report.regional_block_value = entry.block_value
        CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS proof
        CROSS JOIN LATERAL knowledge.regional_mandate_shortlist(proof.observation_id, entry.block_value,
             CASE WHEN endpoint.role = 'reference' THEN report.regional_competition_scope END) AS peer
        CROSS JOIN LATERAL (VALUES (
            CASE WHEN endpoint.role = 'reference' THEN endpoint.person ELSE peer.person_id END,
            CASE WHEN endpoint.role = 'mention' THEN endpoint.person ELSE peer.person_id END
        )) AS rival(claimant_id, subject_id)
        WHERE (report.method, report.rule_version) = (method_key, version) AND report.closed_at IS NULL
          AND report.regional_block_value IS NOT NULL
          AND (proof.affiliation_identity_role, proof.person_id) = (endpoint.role, endpoint.person)
          AND (endpoint.role = 'mention' OR endpoint.person = selected_subject
               OR report.regional_competition_scope = selected_scope)
          AND (endpoint.role = 'reference' OR proof.competition_scope = report.regional_competition_scope)
          AND (
              (rival.claimant_id = selected_claimant AND rival.subject_id <> selected_subject
                  AND report.regional_competition_scope = selected_scope)
              OR (rival.subject_id = selected_subject AND rival.claimant_id <> selected_claimant)
              OR rival.claimant_id = selected_subject OR rival.subject_id = selected_claimant
          )
    );
END;
$$;
CREATE OR REPLACE FUNCTION knowledge.regional_mandate_candidate_pairs(scope_key text, claimants uuid[], aliases uuid[] DEFAULT NULL)
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint,
               decision_observation_id bigint, competition_scope text)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH indexed_mentions AS MATERIALIZED (
        SELECT entry.observation_id, entry.block_value, entry.representative,
               jsonb_build_array(batch.source, batch.publication_scope)::text AS competition_scope
        FROM knowledge.reconciliation_candidate_evidence AS entry
        JOIN ingestion.position_observation AS position ON position.observation_id = entry.observation_id
        JOIN ingestion.batch AS batch ON batch.id = position.batch_id
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'regional-mandate', 'mention')
          AND (scope_key IS NULL OR batch.publication_scope = scope_key)
          AND (aliases IS NULL OR entry.representative = ANY(aliases::text[]))
          AND (claimants IS NULL OR EXISTS (
              SELECT FROM knowledge.reconciliation_candidate_evidence AS reference
              WHERE (reference.visibility_scope, reference.target_kind, reference.block_kind, reference.block_value)
                  = ('public', 'regional-mandate', 'reference', entry.block_value)
                AND reference.representative = ANY(claimants::text[])
          ))
    ), requested_scopes AS (
        SELECT DISTINCT block_value, competition_scope FROM indexed_mentions
    ), ready_scopes AS MATERIALIZED (
        SELECT requested.*
        FROM requested_scopes AS requested
        WHERE NOT EXISTS (
            SELECT FROM knowledge.identity_resolution_deferral AS report
            WHERE (report.regional_block_value, report.regional_competition_scope) =
                  (requested.block_value, requested.competition_scope) AND report.closed_at IS NULL
        ) AND NOT EXISTS (
            SELECT FROM knowledge.regional_mandate_overflow_witness(requested.block_value, requested.competition_scope)
        )
    )
    SELECT reference.person_id, mention.person_id, reference.observation_id, mention.observation_id,
           mention.competition_scope
    FROM indexed_mentions AS entry
    JOIN ready_scopes USING (block_value, competition_scope)
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(entry.observation_id) AS mention
    CROSS JOIN LATERAL (
        SELECT observation_id, representative FROM knowledge.reconciliation_candidate_evidence AS entry
        WHERE (entry.visibility_scope, entry.target_kind, entry.block_kind, entry.block_value)
              = ('public', 'regional-mandate', 'reference', ready_scopes.block_value)
          AND (claimants IS NULL OR entry.representative = ANY(claimants::text[]))
        OFFSET 0
    ) AS selected
    CROSS JOIN LATERAL knowledge.official_public_affiliation_by_id(selected.observation_id) AS reference
    WHERE mention.elected_mandate AND reference.elected_mandate
      AND (mention.affiliation_identity_role, mention.person_id::text, mention.competition_scope) =
          ('mention', entry.representative, entry.competition_scope)
      AND (reference.affiliation_identity_role, reference.person_id::text) = ('reference', selected.representative)
      AND (reference.name_key, reference.institution_key, reference.normalized_title, reference.mandate_start) =
          (mention.name_key, mention.institution_key, mention.normalized_title, mention.mandate_start)
      AND reference.source <> mention.source AND reference.person_id <> mention.person_id
      AND reference.document_sha256 <> mention.document_sha256;
$$;

