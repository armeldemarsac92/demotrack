-- The restored schema already checks its aliases, exclusion groups and
-- publication rules. In the short schema the same public proof must gate a
-- projection, its participants and every direct link, even before a rebuild.
DO $$
BEGIN
    IF to_regclass('ingestion.observation_visible_at_source') IS NOT NULL THEN
        -- On restored databases, snapshots also carry proofs linked to an
        -- individual assertion. Check them in addition to the historical rules.
        CREATE OR REPLACE VIEW read_model.identity AS
        SELECT proof.entity_id, proof.kind, proof.display_name, proof.normalized_name, proof.observation_id,
               proof.source, proof.source_entity_id, proof.revision, proof.document_id, proof.identity_state
        FROM read_model.identity_document_proof AS proof
        JOIN read_model.projected_identity AS projected USING (entity_id)
        WHERE read_model.identity_source_proof_is_public(projected)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
              WHERE linked.observation_id = proof.observation_id);

        CREATE OR REPLACE VIEW read_model.position AS
        SELECT projected.observation_id, projected.person_id, projected.organization_id,
               detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
               observation.observed_on, detail.effective_from, detail.effective_to,
               projected.source, projected.revision, projected.document_id,
               projected.external_id, observation.locator, observation.assertion_kind, observation.document_references,
               coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
                   AS effective_from_precision,
               coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
                   AS effective_to_precision,
               detail.temporal_conflict, detail.declared_retained,
               projected.employer_person_id, projected.employer_position_observation_id
        FROM read_model.projected_position AS projected
        JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
        JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
        JOIN LATERAL (
            SELECT entity_id FROM read_model.identity WHERE entity_id = projected.person_id OFFSET 0
        ) AS person ON true
        LEFT JOIN LATERAL (
            SELECT entity_id FROM read_model.identity WHERE entity_id = projected.organization_id OFFSET 0
        ) AS organization ON true
        WHERE (projected.organization_id IS NULL OR organization.entity_id IS NOT NULL)
          AND read_model.position_source_proofs_are_public(projected, detail.position_kind)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
              WHERE linked.observation_id = projected.observation_id);
        RETURN;
    END IF;
    CREATE OR REPLACE VIEW ingestion.public_observation AS
    SELECT proof.*
    FROM ingestion.observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.visibility = 'public'
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_document AS linked
          JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
          WHERE linked.observation_id = proof.id)
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawn
          WHERE withdrawn.source = batch.source AND withdrawn.scope = 'observation'
            AND withdrawn.external_id IN (proof.external_id, proof.source_record_id))
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key AS alias
          JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
              (batch.source, alias.scope, alias.external_id)
          WHERE alias.observation_id = proof.id);

    CREATE OR REPLACE VIEW read_model.identity AS
    SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id,
           entry.source, entry.source_entity_id, entry.revision, entry.document_id
    FROM read_model.projected_identity AS entry
    CROSS JOIN LATERAL (
        SELECT FROM ingestion.public_observation AS proof WHERE proof.id = entry.observation_id LIMIT 1
    ) AS visible;

    CREATE OR REPLACE VIEW read_model.position AS
    SELECT entry.observation_id, entry.person_id, entry.organization_id, detail.title, detail.normalized_title,
           detail.position_kind, detail.temporal_status, proof.observed_on, detail.effective_from, detail.effective_to,
           entry.source, entry.revision, entry.document_id, entry.external_id, proof.locator, proof.assertion_kind,
           proof.document_references
    FROM read_model.projected_position AS entry
    JOIN ingestion.position_observation AS detail ON detail.observation_id = entry.observation_id
    CROSS JOIN LATERAL (
        SELECT * FROM ingestion.public_observation AS proof WHERE proof.id = entry.observation_id LIMIT 1
    ) AS proof
    JOIN read_model.identity AS person ON person.entity_id = entry.person_id
    JOIN read_model.identity AS organization ON organization.entity_id = entry.organization_id;
END;
$$;

-- An alias of the current register proof must stop renewal too. Restricted
-- replies intentionally have no public observation and keep their own horizon.
-- awaits projection. Visibility and identity still require the projected proof.
CREATE OR REPLACE FUNCTION knowledge.legal_unit_stock(identifier text)
RETURNS TABLE (outcome text, valid_until timestamptz)
LANGUAGE sql STABLE STRICT AS $$
    WITH capture AS (
        SELECT unit.batch_id, unit.outcome, doc.external_id, doc.collected_at + interval '30 days' AS valid_until
        FROM ingestion.source_scope AS current
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
            (current.source, current.scope, current.revision)
        JOIN ingestion.legal_unit_observation AS unit ON unit.batch_id = batch.id AND unit.siren = current.scope
        JOIN ingestion.document AS doc ON doc.id = batch.document_id
        WHERE current.source = 'entreprises' AND current.scope = identifier
          AND doc.url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || identifier
    ), retired AS (
        SELECT FROM ingestion.withdrawal
        WHERE source = 'entreprises' AND (
            (scope = 'observation' AND external_id = 'entreprises:siren:' || identifier) OR
            (scope = 'document' AND external_id IN ('annuaire:siren:' || identifier,
                (SELECT external_id FROM capture))))
        UNION ALL
        SELECT FROM capture WHERE outcome = 'checked'
          AND NOT EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.batch_id = capture.batch_id)
    )
    SELECT 'withdrawn', NULL::timestamptz WHERE EXISTS (SELECT FROM retired)
    UNION ALL SELECT outcome, valid_until FROM capture
    WHERE valid_until > statement_timestamp() AND NOT EXISTS (SELECT FROM retired);
$$;

CREATE INDEX withdrawal_alias_lookup ON ingestion.observation_withdrawal_key (external_id, scope);

-- Independence and the direct citation refer to the same document.
CREATE OR REPLACE VIEW knowledge.mandate_input AS
SELECT p.observation_id, p.mandate_basis AS basis, p.mandate_role AS role, p.mandate_authorities AS authorities,
       p.position_kind, p.effective_from, p.effective_to, p.temporal_status, proof.observed_on,
       position.person_id, position.organization_id, position.source,
       document.producer, document.sha256, document.url, entry.block_value,
       lower(translate(normalize(btrim(holder.given_name || ' ' || holder.family_name)), '’‐‑', '''--')) AS holder,
       holder.normalized_name_parts AS name_parts
FROM ingestion.position_observation AS p
JOIN read_model.projected_position AS position USING (observation_id)
JOIN ingestion.person_observation AS holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
JOIN ingestion.observation AS proof ON proof.id = p.observation_id
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
JOIN ingestion.document AS document ON (document.source, document.id) =
    (position.source, coalesce(linked.document_id, position.document_id))
JOIN knowledge.reconciliation_candidate_evidence AS entry ON entry.observation_id = p.observation_id
    AND (entry.visibility_scope, entry.target_kind, entry.block_kind) = ('public', 'episode', 'holder-day')
WHERE p.mandate_basis IS NOT NULL AND btrim(holder.family_name) <> '' AND btrim(proof.locator) <> ''
  AND proof.observed_on IS NOT NULL AND btrim(document.producer) <> '' AND btrim(document.url) <> ''
  AND CASE p.mandate_basis
      WHEN 'Appointment' THEN proof.assertion_kind = 'official_decision' AND p.effective_to IS NULL AND p.temporal_status = 'unknown'
      ELSE proof.assertion_kind = 'official_record' AND p.effective_from <= proof.observed_on
           AND (p.effective_to IS NULL OR p.effective_to <= proof.observed_on)
           AND btrim(holder.given_name) <> '' AND holder.normalized_name_parts IS NOT NULL
           AND NOT '' = ANY(holder.normalized_name_parts)
           AND (p.temporal_status = 'ended') = (p.effective_to IS NOT NULL)
  END;

-- Expand a revocation to the native keys already understood by both decision
-- paths. The original observation may no longer be present in a public view.
CREATE FUNCTION knowledge.recheck_withdrawal(removed ingestion.withdrawal, include_direct boolean)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        WITH current AS MATERIALIZED (
            SELECT id FROM knowledge.maintained_batch WHERE source = removed.source
        ), keys AS (
            SELECT current.id, removed.scope AS scope, removed.external_id AS key FROM current
            WHERE include_direct AND removed.scope = 'observation'
            UNION
            SELECT current.id, 'document', document.external_id
            FROM current JOIN ingestion.batch AS batch ON batch.id = current.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE removed.scope = 'document' AND (include_direct OR document.external_id <> removed.external_id)
              AND removed.external_id = ANY(ingestion.document_withdrawal_keys(
                document.source, document.external_id, document.version, document.sha256))
            UNION
            SELECT current.id, 'observation', proof.external_id
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM ingestion.document AS document
                JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
                WHERE removed.scope = 'document' AND document.source = removed.source
                  AND removed.external_id = ANY(ingestion.document_withdrawal_keys(
                      document.source, document.external_id, document.version, document.sha256))
            ) AS alias
            JOIN ingestion.observation AS proof ON proof.id = alias.observation_id
            JOIN current ON current.id = proof.batch_id
        )
        SELECT array_agg(id) AS batches, scope, key FROM keys GROUP BY scope, key
    LOOP
        PERFORM knowledge.refresh_legal_units(affected.batches, NULL, affected.scope, affected.key);
        PERFORM knowledge.reconcile_mandates(affected.batches, affected.scope, affected.key);
    END LOOP;
END;
$$;

-- Revisit prior aliases and linked documents once. The existing native
-- withdrawals have already been applied.
SELECT knowledge.recheck_withdrawal(removed, false) FROM ingestion.withdrawal AS removed;

CREATE FUNCTION knowledge.after_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.recheck_withdrawal(NEW, true);
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_withdrawal AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW EXECUTE FUNCTION knowledge.after_withdrawal();

-- Fetch only the endpoints of the confirmed link before checking their eligibility.
CREATE OR REPLACE VIEW read_model.mandate_identity AS
SELECT link.claim_observation_id, link.decision_observation_id, link.claimant_id, link.subject_id,
       a.basis = 'Appointment' OR a.effective_to IS NOT DISTINCT FROM b.effective_to AS same_episode
FROM knowledge.identity_candidate AS link
CROSS JOIN LATERAL (
    SELECT basis, effective_to FROM knowledge.mandate_input
    WHERE (observation_id, person_id) = (link.claim_observation_id, link.claimant_id) LIMIT 1
) AS a
CROSS JOIN LATERAL (
    SELECT effective_to FROM knowledge.mandate_input
    WHERE (observation_id, person_id) = (link.decision_observation_id, link.subject_id) LIMIT 1
) AS b
WHERE link.method = 'dated_mandate' AND link.rule_version = 1 AND link.state = 'confirmed'
  AND knowledge.candidate_is_current('episode', link.claim_observation_id, NULL)
  AND knowledge.candidate_is_current('episode', link.decision_observation_id, NULL);
