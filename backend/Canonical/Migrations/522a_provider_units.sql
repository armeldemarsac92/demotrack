-- A provider reference is the unit of competition. Keep every current witness
-- of that reference and any decision which still has to be retired.
CREATE INDEX provider_reference_observation ON ingestion.person_observation(source_entity_id, identifier_authority)
    WHERE identifier_authority IS NOT NULL;
CREATE INDEX provider_reference_decision ON knowledge.identity_candidate(reference_id)
    WHERE (method, rule_version) = ('exact_provider_id', 1) AND state <> 'superseded';
CREATE INDEX declaration_review_decision ON knowledge.identity_candidate(subject_id)
    WHERE (method, rule_version) = ('exact_hatvp_parliament_declaration', 1) AND state <> 'superseded';

CREATE VIEW knowledge.provider_reference_input AS
SELECT actor.entity_id, actor.observation_id, actor.source, person.source_entity_id AS reference_id,
       person.identifier_authority AS authority
FROM ingestion.person_observation AS person
CROSS JOIN LATERAL (
    SELECT * FROM read_model.projected_identity
    WHERE observation_id = person.observation_id AND kind = 'person'
      AND source_entity_id = person.source_entity_id
    LIMIT 1
) AS actor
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
WHERE person.identifier_authority IS NOT NULL
  AND person.source_entity_id = person.identifier_authority || ':person:' || actor.source_record_id
  AND NOT EXISTS (
      SELECT FROM ingestion.batch AS newer WHERE newer.source = batch.source
        AND newer.publication_scope = '' AND newer.revision > batch.revision);

CREATE VIEW knowledge.provider_reference_key AS
SELECT person.source_entity_id AS reference_id
FROM ingestion.person_observation person
JOIN ingestion.batch batch ON batch.id = person.batch_id AND batch.publication_scope = ''
JOIN knowledge.source_projection current ON (current.source, current.revision) = (batch.source, batch.revision)
WHERE person.identifier_authority IS NOT NULL
GROUP BY person.identifier_authority, person.source_entity_id
HAVING bool_or(batch.source = person.identifier_authority) AND bool_or(batch.source <> person.identifier_authority)
UNION
SELECT reference_id FROM knowledge.identity_candidate
WHERE (method, rule_version) = ('exact_provider_id', 1) AND state <> 'superseded';

CREATE FUNCTION knowledge.reconcile_provider_references(keys text[], authorities text[])
RETURNS void LANGUAGE plpgsql SET jit = off SET plan_cache_mode = force_custom_plan AS $function$
BEGIN
    IF cardinality(keys) = 0 THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    WITH current_ids AS MATERIALIZED (
        SELECT * FROM knowledge.provider_reference_input
        WHERE (keys IS NULL OR reference_id = ANY(keys))
          AND (authorities IS NULL OR authority = ANY(authorities))
    ), matches AS MATERIALIZED (
        SELECT anchor.observation_id AS claim_id, other.observation_id AS decision_id,
               anchor.entity_id AS canonical_id, other.entity_id AS alias_id, anchor.reference_id,
               CASE WHEN count(*) OVER (PARTITION BY anchor.authority, anchor.reference_id) = 1
                    THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM current_ids AS anchor JOIN current_ids AS other USING (authority, reference_id)
        WHERE anchor.source = anchor.authority AND other.source <> anchor.authority
    ), retired AS (
        UPDATE knowledge.identity_candidate AS decision
        SET state = 'superseded', evaluated_at = clock_timestamp()
        WHERE (decision.method, decision.rule_version) = ('exact_provider_id', 1) AND decision.state <> 'superseded'
          AND (keys IS NULL OR decision.reference_id = ANY(keys))
          AND (authorities IS NULL OR EXISTS (SELECT FROM unnest(authorities) a(authority)
                   WHERE starts_with(decision.reference_id, a.authority || ':person:')))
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
END
$function$;

CREATE FUNCTION knowledge.reconcile_provider_references(keys text[])
RETURNS void LANGUAGE sql SET jit = off AS $$
    SELECT knowledge.reconcile_provider_references(keys, NULL::text[]);
$$;

-- Keep batch and withdrawal calls on the same reconciliation rule. An old
-- edition of a source can still identify the authority and a withdrawn key.
CREATE OR REPLACE FUNCTION knowledge.reconcile_provider_people(changed_source text, withdrawn_key text DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $function$
DECLARE
    authorities text[];
    keys text[];
BEGIN
    SELECT ARRAY(
        SELECT DISTINCT person.identifier_authority
        FROM ingestion.batch AS batch
        JOIN ingestion.person_observation AS person ON person.batch_id = batch.id
        WHERE batch.source = changed_source AND batch.publication_scope = ''
          AND person.identifier_authority IS NOT NULL
    ) INTO authorities;
    IF cardinality(authorities) = 0 THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF withdrawn_key IS NOT NULL THEN
        SELECT ARRAY(
            SELECT DISTINCT person.source_entity_id
            FROM ingestion.person_observation AS person
            JOIN ingestion.batch AS batch ON batch.id = person.batch_id
            JOIN ingestion.observation AS proof ON proof.id = person.observation_id
            WHERE batch.source = changed_source AND person.identifier_authority = ANY(authorities)
              AND starts_with(person.source_entity_id, person.identifier_authority || ':person:')
              AND (withdrawn_key IN (proof.external_id, proof.source_record_id) OR EXISTS (
                  SELECT FROM ingestion.observation_withdrawal_key AS alias
                  WHERE (alias.observation_id, alias.scope, alias.external_id) = (proof.id, 'observation', withdrawn_key)))
        ) INTO keys;
    END IF;
    PERFORM knowledge.reconcile_provider_references(keys, authorities);
END
$function$;

-- Enumerate potential filings without evaluating parliamentary mandates for
-- every alias on each page. The decision rule still reads all eligible XML
-- and every competing filing for each requested alias.
CREATE VIEW knowledge.declaration_review_key AS
SELECT mapped.person_id AS alias_id
FROM ingestion.permitted_hatvp_xml AS xml
CROSS JOIN ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.declaration_observation AS entry ON (entry.batch_id, entry.provider_id, entry.provider_version) =
    (export.batch_id, xml.declaration_id, xml.declaration_version) AND entry.declaration_kind IN ('DI','DIA')
JOIN knowledge.declaration AS mapped ON mapped.observation_id = entry.observation_id
UNION
SELECT subject_id FROM knowledge.identity_candidate
WHERE (method, rule_version) = ('exact_hatvp_parliament_declaration', 1) AND state <> 'superseded';

CREATE FUNCTION knowledge.recheck_declaration_links(reason text, aliases uuid[])
RETURNS void LANGUAGE plpgsql SET jit = off SET plan_cache_mode = force_custom_plan AS $recheck$
DECLARE
    rule CONSTANT text := 'exact_hatvp_parliament_declaration';
    collected_by text;
BEGIN
    IF cardinality(aliases) = 0 OR NOT EXISTS (SELECT FROM ingestion.hatvp_parliament_index) THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF reason IN ('scheduled_collection', 'manual_import') THEN
        collected_by := reason;
        reason := CASE WHEN reason = 'manual_import' THEN 'manual_proof_publication' ELSE 'deferred_recheck' END;
    END IF;
    IF to_regclass('knowledge.hatvp_parliament_recheck') IS NOT NULL THEN
        IF aliases IS NULL THEN
            -- Historical full rechecks consume their queue atomically.
            WITH pending AS (DELETE FROM knowledge.hatvp_parliament_recheck RETURNING collection_origin)
            SELECT coalesce(collected_by, CASE WHEN count(DISTINCT collection_origin) = 1 THEN min(collection_origin) END)
            INTO collected_by FROM pending;
        ELSE
            -- A partial review records the same origin and leaves the queue for the completed sweep.
            SELECT coalesce(collected_by, CASE WHEN count(DISTINCT collection_origin) = 1 THEN min(collection_origin) END)
            INTO collected_by FROM knowledge.hatvp_parliament_recheck;
        END IF;
    END IF;

    WITH statements AS MATERIALIZED (
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, reference_id,
               declaration_observation_id, xml_document_id, index_document_id,
               jsonb_build_array(reference_id, declaration_observation_id, xml_document_id, index_document_id) AS piece
        FROM read_model.hatvp_parliament_identity_candidate
        WHERE aliases IS NULL OR alias_id = ANY(aliases)
    ), proposals AS (
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, min(reference_id) AS reference_id,
               sha256(convert_to(jsonb_agg(DISTINCT piece ORDER BY piece)::text, 'UTF8')) AS fingerprint,
               CASE WHEN count(*) OVER (PARTITION BY alias_id) = 1 THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM statements GROUP BY canonical_id, alias_id, canonical_observation_id, alias_observation_id
    ), prior AS (
        SELECT d.*, latest.proof_fingerprint AS fingerprint, latest.current_state
        FROM knowledge.identity_candidate AS d
        LEFT JOIN LATERAL (
            SELECT proof_fingerprint, current_state FROM knowledge.identity_resolution_transition AS t
            WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
                  (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
            ORDER BY id DESC LIMIT 1
        ) AS latest ON true
        WHERE (d.method, d.rule_version) = (rule, 1) AND d.state <> 'superseded'
          AND (aliases IS NULL OR d.subject_id = ANY(aliases))
    ), changed AS MATERIALIZED (
        SELECT coalesce(p.canonical_observation_id, d.claim_observation_id) AS claim,
               coalesce(p.alias_observation_id, d.decision_observation_id) AS decision,
               coalesce(p.canonical_id, d.claimant_id) AS claimant, coalesce(p.alias_id, d.subject_id) AS subject,
               coalesce(p.reference_id, d.reference_id) AS reference_id, p.fingerprint, d.state AS before,
               coalesce(p.state, 'superseded') AS after
        FROM proposals AS p FULL JOIN prior AS d
          ON (d.claim_observation_id, d.decision_observation_id) = (p.canonical_observation_id, p.alias_observation_id)
        WHERE (d.state, d.current_state, d.fingerprint, d.reference_id) IS DISTINCT FROM
              (p.state, p.state, p.fingerprint, p.reference_id)
           OR EXISTS (
               SELECT FROM statements AS s
               WHERE (s.canonical_observation_id, s.alias_observation_id) = (p.canonical_observation_id, p.alias_observation_id)
                 AND NOT EXISTS (SELECT FROM knowledge.hatvp_parliament_active_decision_evidence AS recorded
                     WHERE (recorded.canonical_observation_id, recorded.alias_observation_id,
                            recorded.reference_id, recorded.index_document_id, recorded.xml_document_id) =
                           (s.canonical_observation_id, s.alias_observation_id,
                            s.reference_id, s.index_document_id, s.xml_document_id)))
    ), decisions AS (
        INSERT INTO knowledge.identity_candidate (
            method, rule_version, claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state)
        SELECT rule, 1, claim, decision, claimant, subject, reference_id, after FROM changed
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
        DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
        RETURNING claim_observation_id, decision_observation_id
    ), transitions AS (
        INSERT INTO knowledge.identity_resolution_transition (
            method, rule_version, claim_observation_id, decision_observation_id, previous_state, current_state,
            proof_fingerprint, origin, proof_collection_origin)
        SELECT rule, 1, claim, decision, before, after, fingerprint, reason, collected_by
        FROM changed JOIN decisions ON (claim_observation_id, decision_observation_id) = (claim, decision)
        RETURNING id, claim_observation_id, decision_observation_id
    )
    INSERT INTO knowledge.hatvp_parliament_decision_evidence (
        canonical_observation_id, alias_observation_id, declaration_observation_id, reference_id,
        xml_document_id, index_document_id, transition_id)
    SELECT canonical_observation_id, alias_observation_id, declaration_observation_id, reference_id,
           xml_document_id, index_document_id, t.id
    FROM statements AS s JOIN transitions AS t
      ON (t.claim_observation_id, t.decision_observation_id) = (s.canonical_observation_id, s.alias_observation_id);
END
$recheck$;

-- Manual imports and withdrawals still consume pending publications atomically.
CREATE OR REPLACE FUNCTION knowledge.recheck_provider_links(reason text DEFAULT 'rebuild_repair')
RETURNS void LANGUAGE sql SET jit = off AS $$
    SELECT knowledge.recheck_declaration_links(reason, NULL::uuid[]);
$$;
