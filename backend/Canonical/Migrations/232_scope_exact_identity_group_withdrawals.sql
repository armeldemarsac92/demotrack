-- A withdrawn source group governs every edition that carries the group.
CREATE OR REPLACE FUNCTION knowledge.exact_identity_withdrawal_references(method_key text, requested_version integer, changed_source text,
                                                                 withdrawal_scope text, withdrawal_key text)
RETURNS TABLE (reference_id text) LANGUAGE sql STABLE AS $$
    WITH requested_observations AS MATERIALIZED (
        SELECT observation.id, observation.visibility
        FROM ingestion.batch AS batch
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        WHERE withdrawal_scope = 'observation' AND batch.source = changed_source
          AND observation.external_id = withdrawal_key
    ), successor_keys AS MATERIALIZED (
        SELECT alias.scope, alias.external_id
        FROM requested_observations AS observation
        JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
        WHERE alias.carry_forward
    ), withdrawal_keys AS (
        SELECT withdrawal_scope AS scope, withdrawal_key AS external_id
        UNION SELECT scope, external_id FROM successor_keys
    ), requested_groups AS MATERIALIZED (
        SELECT DISTINCT membership.group_key
        FROM (
            SELECT id FROM requested_observations WHERE visibility = 'public'
            UNION
            SELECT target.id
            FROM ingestion.observation_withdrawal_key AS alias
            JOIN ingestion.observation AS target ON target.id = alias.observation_id
            JOIN ingestion.batch AS batch ON batch.id = target.batch_id
            WHERE withdrawal_scope = 'observation' AND (alias.scope, alias.external_id) = ('observation', withdrawal_key)
              AND batch.source = changed_source AND target.visibility = 'public'
        ) AS target
        JOIN ingestion.observation_exclusion_group AS membership ON membership.observation_id = target.id
    )
    SELECT DISTINCT candidate.reference_id
    FROM knowledge.identity_candidate AS candidate
    JOIN knowledge.exact_identity_adapter AS adapter ON (adapter.method, adapter.rule_version, adapter.source)
        = (candidate.method, candidate.rule_version, changed_source)
    JOIN ingestion.observation AS proof ON proof.id = CASE WHEN adapter.is_anchor
        THEN candidate.claim_observation_id ELSE candidate.decision_observation_id END
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = changed_source
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE (candidate.method, candidate.rule_version) = (method_key, requested_version) AND candidate.state <> 'superseded'
      AND (
          EXISTS (
              SELECT FROM withdrawal_keys AS key
              WHERE (key.scope = 'observation' AND key.external_id IN (proof.external_id, proof.source_record_id))
                 OR (key.scope = 'document' AND key.external_id = ANY(ingestion.document_withdrawal_keys(
                     document.source, document.external_id, document.version, document.sha256)))
                 OR EXISTS (
                     SELECT FROM ingestion.observation_withdrawal_key AS alias WHERE alias.observation_id = proof.id
                       AND (alias.scope, alias.external_id) = (key.scope, key.external_id)
                 )
          )
          OR EXISTS (
              SELECT FROM ingestion.observation_exclusion_group AS guarded
              JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
                  AND withdrawn.group_key = guarded.group_key
              JOIN requested_groups AS requested ON requested.group_key = guarded.group_key
              WHERE guarded.observation_id = proof.id
                AND NOT (coalesce(guarded.member_key, proof.external_id) = ANY(withdrawn.retained_keys))
          )
      );
$$;
