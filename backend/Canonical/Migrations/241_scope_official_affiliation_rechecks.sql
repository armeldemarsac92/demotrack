CREATE FUNCTION ingestion.withdrawal_lookup_keys(changed_source text, withdrawal_scope text, withdrawal_key text)
RETURNS TABLE (scope text, external_id text) LANGUAGE sql STABLE AS $$
    SELECT withdrawal_scope, withdrawal_key
    UNION
    SELECT alias.scope, alias.external_id
    FROM ingestion.batch AS batch
    JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
    JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
    WHERE withdrawal_scope = 'observation' AND batch.source = changed_source
      AND observation.external_id = withdrawal_key AND alias.carry_forward;
$$;

CREATE FUNCTION ingestion.observations_affected_by_withdrawal(
    changed_source text, withdrawal_scope text, withdrawal_key text)
RETURNS SETOF bigint LANGUAGE sql STABLE AS $$
    WITH requested_observations AS MATERIALIZED (
        SELECT observation.id, observation.visibility
        FROM ingestion.batch AS batch
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        WHERE withdrawal_scope = 'observation' AND batch.source = changed_source
          AND observation.external_id = withdrawal_key
    ), withdrawal_keys AS MATERIALIZED (
        SELECT * FROM ingestion.withdrawal_lookup_keys(changed_source, withdrawal_scope, withdrawal_key)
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
    SELECT proof.id
    FROM withdrawal_keys AS key
    JOIN ingestion.batch AS batch ON batch.source = changed_source
    JOIN ingestion.observation AS proof ON (proof.batch_id, proof.external_id) = (batch.id, key.external_id)
    WHERE key.scope = 'observation'
    UNION
    SELECT proof.id
    FROM withdrawal_keys AS key
    JOIN ingestion.batch AS batch ON batch.source = changed_source
    JOIN ingestion.observation AS proof ON (proof.batch_id, proof.source_record_id) = (batch.id, key.external_id)
    WHERE key.scope = 'observation'
    UNION
    SELECT proof.id
    FROM withdrawal_keys AS key
    JOIN ingestion.observation_withdrawal_key AS alias ON (alias.scope, alias.external_id) = (key.scope, key.external_id)
    JOIN ingestion.observation AS proof ON proof.id = alias.observation_id
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = changed_source
    UNION
    SELECT proof.id
    FROM withdrawal_keys AS key
    JOIN ingestion.document AS document ON document.source = changed_source
        AND key.external_id = ANY(ingestion.document_withdrawal_keys(document.source, document.external_id, document.version, document.sha256))
    JOIN ingestion.batch AS batch ON batch.document_id = document.id AND batch.source = document.source
    JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
    WHERE key.scope = 'document'
    UNION
    SELECT proof.id
    FROM requested_groups AS requested
    JOIN ingestion.withdrawal_group AS withdrawn ON (withdrawn.source, withdrawn.group_key) = (changed_source, requested.group_key)
    JOIN ingestion.observation_exclusion_group AS guarded ON guarded.group_key = withdrawn.group_key
    JOIN ingestion.observation AS proof ON proof.id = guarded.observation_id
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = changed_source
    WHERE NOT (coalesce(guarded.member_key, proof.external_id) = ANY(withdrawn.retained_keys));
$$;

CREATE OR REPLACE FUNCTION knowledge.exact_identity_withdrawal_references(
    method_key text, requested_version integer, changed_source text, withdrawal_scope text, withdrawal_key text)
RETURNS TABLE (reference_id text) LANGUAGE sql STABLE AS $$
    WITH affected AS MATERIALIZED (
        SELECT id FROM ingestion.observations_affected_by_withdrawal(changed_source, withdrawal_scope, withdrawal_key) AS matched(id)
    )
    SELECT DISTINCT candidate.reference_id
    FROM affected
    JOIN knowledge.exact_identity_adapter AS adapter ON (adapter.method, adapter.rule_version, adapter.source) =
        (method_key, requested_version, changed_source)
    JOIN knowledge.identity_candidate AS candidate ON (candidate.method, candidate.rule_version) = (adapter.method, adapter.rule_version)
        AND (adapter.is_anchor AND candidate.claim_observation_id = affected.id
             OR NOT adapter.is_anchor AND candidate.decision_observation_id = affected.id)
    WHERE candidate.state <> 'superseded';
$$;

CREATE FUNCTION knowledge.official_affiliation_withdrawal_claimants(
    method_key text, version integer, withdrawal_source text, withdrawal_scope text, withdrawal_key text)
RETURNS SETOF uuid LANGUAGE sql STABLE SET jit = off AS $$
    WITH requested_document_keys AS MATERIALIZED (
        SELECT key.external_id FROM ingestion.withdrawal_lookup_keys(withdrawal_source, withdrawal_scope, withdrawal_key) AS key
        WHERE key.scope = 'document'
    ), affected_evidence AS MATERIALIZED (
        SELECT matched.id
        FROM ingestion.observations_affected_by_withdrawal(withdrawal_source, withdrawal_scope, withdrawal_key) AS matched(id)
        WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(matched.id))
        UNION
        SELECT linked.observation_id
        FROM requested_document_keys AS requested
        JOIN ingestion.withdrawn_document AS document ON (document.source, document.withdrawal_key) = (withdrawal_source, requested.external_id)
        JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
        UNION
        SELECT observation.id
        FROM requested_document_keys AS requested
        JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
            (withdrawal_source, 'document', requested.external_id) AND withdrawn.source = 'jorf'
        JOIN ingestion.document AS document ON document.source = withdrawn.source
          AND starts_with(withdrawn.external_id, 'jorf:' || document.sha256 || ':year:')
        JOIN ingestion.batch AS batch ON batch.document_id = document.id AND batch.source = document.source
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        WHERE ingestion.jorf_stock_withdrawal_applies(requested.external_id, document.version, document.sha256, observation.observed_on)
    ), affected_positions AS MATERIALIZED (
        SELECT role.observation_id, role.affiliation_identity_role
        FROM affected_evidence AS affected
        JOIN ingestion.position_observation AS role ON role.observation_id = affected.id
        WHERE role.affiliation_identity_role IS NOT NULL
        UNION
        SELECT role.observation_id, role.affiliation_identity_role
        FROM affected_evidence AS affected
        JOIN ingestion.person_observation AS person ON person.observation_id = affected.id
        JOIN ingestion.position_observation AS role ON (role.batch_id, role.person_key) = (person.batch_id, person.source_entity_id)
        WHERE role.affiliation_identity_role IS NOT NULL
        UNION
        SELECT role.observation_id, role.affiliation_identity_role
        FROM affected_evidence AS affected
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = affected.id
        JOIN ingestion.position_observation AS role ON (role.batch_id, role.organization_key) = (organization.batch_id, organization.source_entity_id)
        WHERE role.affiliation_identity_role IS NOT NULL
    )
    SELECT DISTINCT candidate.claimant_id
    FROM affected_positions AS role
    JOIN knowledge.identity_candidate AS candidate ON
        (role.affiliation_identity_role = 'reference' AND role.observation_id = candidate.claim_observation_id
         OR role.affiliation_identity_role = 'mention' AND role.observation_id = candidate.decision_observation_id)
    CROSS JOIN LATERAL (
        SELECT input.observation_id, input.person_id, input.affiliation_identity_role
        FROM knowledge.official_public_position_input AS input
        WHERE (input.observation_id, input.affiliation_identity_role) = (role.observation_id, role.affiliation_identity_role)
          AND input.person_id = CASE WHEN role.affiliation_identity_role = 'reference' THEN candidate.claimant_id ELSE candidate.subject_id END
        LIMIT 1
    ) AS endpoint
    WHERE (candidate.method, candidate.rule_version) = (method_key, version) AND candidate.state <> 'superseded'
      AND NOT EXISTS (
          SELECT FROM knowledge.official_public_position_proof AS proof
          WHERE (proof.observation_id, proof.person_id, proof.affiliation_identity_role) =
                (endpoint.observation_id, endpoint.person_id, endpoint.affiliation_identity_role)
      );
$$;

CREATE FUNCTION knowledge.official_affiliation_pending_claimants(method_key text, version integer, claimants uuid[])
RETURNS SETOF uuid LANGUAGE sql STABLE AS $$
    -- The recorded position identifies the origin. Its revision may already have been replaced.
    SELECT DISTINCT candidate.claimant_id
    FROM knowledge.identity_candidate AS candidate
    CROSS JOIN LATERAL (VALUES (candidate.claim_observation_id), (candidate.decision_observation_id))
        AS endpoint(observation_id)
    JOIN ingestion.position_observation AS position ON position.observation_id = endpoint.observation_id
    JOIN ingestion.batch AS origin ON origin.id = position.batch_id
    LEFT JOIN knowledge.source_projection AS projected_source
        ON projected_source.source = origin.source AND origin.publication_scope = ''
    LEFT JOIN ingestion.source_scope AS accepted_scope
        ON (accepted_scope.source, accepted_scope.scope) = (origin.source, origin.publication_scope)
    LEFT JOIN knowledge.scope_projection AS projected_scope
        ON (projected_scope.source, projected_scope.scope) = (accepted_scope.source, accepted_scope.scope)
    WHERE (candidate.method, candidate.rule_version) = (method_key, version)
      AND candidate.state <> 'superseded' AND candidate.claimant_id = ANY(claimants)
      AND CASE WHEN origin.publication_scope = '' THEN
          read_model.source_edition_is_current(origin.source, projected_source.revision) IS NOT TRUE
      ELSE accepted_scope.revision IS DISTINCT FROM projected_scope.revision END;
$$;
