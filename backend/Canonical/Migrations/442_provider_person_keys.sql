-- Only a connector that checked an official person identifier can assert its authority.
ALTER TABLE ingestion.person_observation ADD COLUMN identifier_authority text;
UPDATE ingestion.person_observation AS person SET identifier_authority = 'assemblee'
FROM ingestion.batch AS batch, ingestion.observation AS proof
WHERE batch.id = person.batch_id AND batch.source IN ('assemblee', 'assemblee-archives')
  AND proof.id = person.observation_id AND proof.assertion_kind = 'official_record'
  AND proof.source_record_id ~ '^PA[0-9]+$'
  AND person.source_entity_id = 'assemblee:person:' || proof.source_record_id;
CREATE INDEX provider_person_batch ON ingestion.person_observation (batch_id, identifier_authority)
    WHERE identifier_authority IS NOT NULL;

CREATE FUNCTION knowledge.reconcile_provider_people(changed_source text, withdrawn_key text DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $function$
DECLARE
    authority text;
BEGIN
    FOR authority IN
        SELECT DISTINCT person.identifier_authority
        FROM ingestion.batch AS batch
        JOIN ingestion.person_observation AS person ON person.batch_id = batch.id
        WHERE batch.source = changed_source AND batch.publication_scope = ''
          AND person.identifier_authority IS NOT NULL
        ORDER BY 1
    LOOP
        -- Use the same lock as withdrawals and the other identity decisions.
        PERFORM pg_advisory_xact_lock(501794120947239668);
        WITH affected AS MATERIALIZED (
            SELECT DISTINCT person.source_entity_id
            FROM ingestion.person_observation AS person
            JOIN ingestion.batch AS batch ON batch.id = person.batch_id
            JOIN ingestion.observation AS proof ON proof.id = person.observation_id
            WHERE withdrawn_key IS NOT NULL AND batch.source = changed_source
              AND person.identifier_authority = authority
              AND (withdrawn_key IN (proof.external_id, proof.source_record_id) OR EXISTS (
                  SELECT FROM ingestion.observation_withdrawal_key AS alias
                  WHERE (alias.observation_id, alias.scope, alias.external_id) = (proof.id, 'observation', withdrawn_key)))
        ), current_ids AS MATERIALIZED (
            SELECT actor.entity_id, actor.observation_id, actor.source, actor.source_entity_id AS reference_id
            FROM ingestion.person_observation AS person
            JOIN read_model.projected_identity AS actor ON actor.observation_id = person.observation_id
                AND actor.kind = 'person' AND actor.source_entity_id = person.source_entity_id
            JOIN ingestion.batch AS batch ON batch.id = person.batch_id AND batch.publication_scope = ''
                AND (batch.source, batch.revision, batch.document_id) = (actor.source, actor.revision, actor.document_id)
            JOIN knowledge.source_projection AS current ON (current.source, current.revision) = (actor.source, actor.revision)
            JOIN knowledge.identity AS registered ON registered.id = actor.entity_id
                AND (registered.source, registered.kind, registered.source_entity_id) =
                    (actor.source, actor.kind, actor.source_entity_id)
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.public_observation AS proof
                WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id, proof.source_record_id) =
                      (actor.observation_id, batch.id, actor.kind, actor.external_id, actor.source_record_id)
                  AND proof.assertion_kind = 'official_record'
                LIMIT 1
            ) AS visible
            WHERE person.identifier_authority = authority
              AND person.source_entity_id = authority || ':person:' || actor.source_record_id
              AND (withdrawn_key IS NULL OR person.source_entity_id IN (SELECT source_entity_id FROM affected))
              AND NOT EXISTS (
                  SELECT FROM ingestion.batch AS newer WHERE newer.source = batch.source
                    AND newer.publication_scope = '' AND newer.revision > batch.revision)
        ), matches AS MATERIALIZED (
            SELECT anchor.observation_id AS claim_id, other.observation_id AS decision_id,
                   anchor.entity_id AS canonical_id, other.entity_id AS alias_id, anchor.reference_id,
                   CASE WHEN count(*) OVER (PARTITION BY anchor.reference_id) = 1
                        THEN 'confirmed' ELSE 'ambiguous' END AS state
            FROM current_ids AS anchor JOIN current_ids AS other USING (reference_id)
            WHERE anchor.source = authority AND other.source <> authority
        ), retired AS (
            UPDATE knowledge.identity_candidate AS decision
            SET state = 'superseded', evaluated_at = clock_timestamp()
            WHERE (decision.method, decision.rule_version) = ('exact_provider_id', 1) AND decision.state <> 'superseded'
              AND starts_with(decision.reference_id, authority || ':person:')
              AND (withdrawn_key IS NULL OR decision.reference_id IN (SELECT source_entity_id FROM affected))
              AND NOT EXISTS (
                  SELECT FROM matches WHERE (claim_id, decision_id) =
                      (decision.claim_observation_id, decision.decision_observation_id))
        )
        INSERT INTO knowledge.identity_candidate AS prior (
            method, rule_version, claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state)
        SELECT 'exact_provider_id', 1, claim_id, decision_id, canonical_id, alias_id, reference_id, state FROM matches
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method) DO UPDATE
        SET state = EXCLUDED.state, evaluated_at = clock_timestamp()
        WHERE prior.state <> EXCLUDED.state;
    END LOOP;
END
$function$;

-- The restored schema already resolves published person links and checks the proofs.
DO $migration$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        RETURN;
    END IF;

    CREATE VIEW read_model.current_person_link AS
    SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id
    FROM knowledge.identity_candidate AS decision
    WHERE (decision.method, decision.rule_version, decision.state) = ('exact_provider_id', 1, 'confirmed')
      AND 2 = (
          SELECT count(*)
          FROM (VALUES (decision.claimant_id, decision.claim_observation_id),
                       (decision.subject_id, decision.decision_observation_id)) AS endpoint(id, proof)
          CROSS JOIN LATERAL (
              SELECT FROM read_model.identity AS person
              WHERE (person.entity_id, person.observation_id, person.source_entity_id) =
                    (endpoint.id, endpoint.proof, decision.reference_id)
              LIMIT 1
          ) AS visible);

    CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
    SELECT subject_id AS alias_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('exact_provider_id', 1, 'confirmed');

    CREATE OR REPLACE VIEW read_model.search_alias AS
    SELECT claimant_id AS alias_id, subject_id AS canonical_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('exact_legal_unit_siren', 1, 'confirmed')
    UNION ALL
    SELECT subject_id, claimant_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('exact_provider_id', 1, 'confirmed');

    CREATE OR REPLACE FUNCTION read_model.directory_visible_anchor(identity_id uuid) RETURNS uuid
    LANGUAGE sql STABLE STRICT AS $anchor$
        SELECT coalesce((SELECT canonical_id FROM read_model.current_person_link WHERE alias_id = identity_id), identity_id)
    $anchor$;

    CREATE OR REPLACE FUNCTION read_model.directory_identity_state(identity_id uuid) RETURNS text
    LANGUAGE sql STABLE STRICT AS $state$
        SELECT CASE WHEN EXISTS (
            SELECT FROM read_model.projected_position AS role
            WHERE role.person_id = identity_id AND role.employer_person_id IS NOT NULL
        ) THEN 'provisional'
        WHEN EXISTS (SELECT FROM read_model.current_person_link WHERE canonical_id = identity_id) THEN 'corroborated'
        ELSE 'source_identity' END
    $state$;

    CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
    RETURNS TABLE(entity_id uuid, kind text, display_name text)
    LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $node$
    DECLARE
        resolved uuid;
    BEGIN
        IF EXISTS (
            SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = requested_id
              AND (link.method, link.rule_version, link.state) = ('exact_legal_unit_siren', 1, 'confirmed')
        ) THEN
            SELECT (array_agg(binding.alias_id))[1] INTO resolved
            FROM read_model.lobbying_legal_unit_identity_evidence AS binding
            WHERE binding.canonical_id = requested_id HAVING count(*) = 1;
        END IF;
        RETURN QUERY
        SELECT item.entity_id, item.kind, item.display_name
        FROM read_model.identity AS item
        JOIN knowledge.published_revision AS published USING (source, revision)
        WHERE item.entity_id = coalesce(resolved, read_model.directory_visible_anchor(requested_id))
          AND published.visible LIMIT 1;
        IF NOT FOUND THEN
            RETURN QUERY
            SELECT unit.entity_id, 'organization'::text, unit.display_name
            FROM knowledge.verified_unit AS unit WHERE unit.entity_id = requested_id;
        END IF;
    END;
    $node$;

    CREATE OR REPLACE FUNCTION read_model.graph_incidence(root_id uuid, root_kind text, after_id bigint)
    RETURNS TABLE(members uuid[], hidden bigint[], additional bigint[])
    LANGUAGE sql STABLE STRICT ROWS 1 AS $incidence$
        SELECT ARRAY[root_id] || CASE WHEN root_kind = 'person' THEN ARRAY(
            SELECT alias_id FROM read_model.current_person_link WHERE canonical_id = root_id
        ) ELSE ARRAY(
            SELECT (array_agg(link.canonical_id))[1] FROM read_model.lobbying_legal_unit_identity_evidence AS link
            WHERE link.alias_id = root_id HAVING count(*) = 1
        ) END, '{}'::bigint[], '{}'::bigint[]
    $incidence$;
END
$migration$;
