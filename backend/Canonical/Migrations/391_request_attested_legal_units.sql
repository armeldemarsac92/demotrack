CREATE INDEX enrichment_admitted_need ON knowledge.enrichment_request
    (kind, priority DESC, next_attempt_at, request_key)
    WHERE admission_event_id IS NOT NULL;

-- Local maintenance also follows register scopes. These batches never grant
-- visibility to a private document capture in knowledge.published_revision.
CREATE VIEW knowledge.maintained_batch AS
SELECT batch.id, current.source, current.scope, current.revision
FROM knowledge.published_revision AS current
JOIN ingestion.batch AS batch USING (source, revision)
WHERE current.visible OR EXISTS (
    SELECT FROM ingestion.legal_unit_observation AS unit WHERE unit.batch_id = batch.id);

-- An accepted register edition is usable for scheduling even while its event
-- awaits projection. Visibility and identity still require the projected proof.
CREATE FUNCTION knowledge.legal_unit_stock(identifier text)
RETURNS TABLE (outcome text, valid_until timestamptz)
LANGUAGE sql STABLE STRICT AS $$
    WITH capture AS (
        SELECT unit.outcome, doc.external_id, doc.collected_at + interval '30 days' AS valid_until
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
    )
    SELECT 'withdrawn', NULL::timestamptz WHERE EXISTS (SELECT FROM retired)
    UNION ALL SELECT outcome, valid_until FROM capture
    WHERE valid_until > statement_timestamp() AND NOT EXISTS (SELECT FROM retired);
$$;

-- Revisit both sides of a correction. Identify the affected SIRENs before
-- probing any proof. The public evidence view owns the admissibility rules.
CREATE FUNCTION knowledge.refresh_legal_units(batches uuid[], admitted uuid,
    withdrawal_kind text DEFAULT NULL, withdrawal_key text DEFAULT NULL)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected text[];
    registered text[];
BEGIN
    SELECT array_agg(DISTINCT key ORDER BY key) INTO affected FROM (
        SELECT substr(reference, 7) AS key
        FROM ingestion.organization_observation AS org
        JOIN ingestion.observation AS proof ON proof.id = org.observation_id
        JOIN ingestion.batch AS batch ON batch.id = org.batch_id
        JOIN ingestion.document AS doc ON doc.id = batch.document_id
        CROSS JOIN LATERAL unnest(org.registry_identifiers) AS reference
        WHERE org.batch_id = ANY(batches) AND reference ~ '^siren:[0-9]{9}$'
          AND (withdrawal_kind IS NULL
            OR (withdrawal_kind = 'document' AND withdrawal_key = doc.external_id)
            OR (withdrawal_kind = 'observation' AND withdrawal_key IN (proof.external_id, proof.source_record_id))
            OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key AS alias
                       WHERE (alias.observation_id, alias.scope, alias.external_id) =
                             (proof.id, withdrawal_kind, withdrawal_key)))
        UNION ALL
        SELECT unit.siren FROM ingestion.legal_unit_observation AS unit
        JOIN ingestion.batch AS batch ON batch.id = unit.batch_id
        JOIN ingestion.document AS doc ON doc.id = batch.document_id
        WHERE unit.batch_id = ANY(batches) AND (withdrawal_kind IS NULL
            OR (withdrawal_kind = 'document' AND doc.external_id = withdrawal_key)
            OR (withdrawal_kind = 'observation' AND withdrawal_key = 'entreprises:siren:' || unit.siren))
    ) AS touched;
    IF affected IS NULL THEN
        RETURN;
    END IF;

    PERFORM pg_advisory_xact_lock(501794120947239668);
    SELECT array_agg(DISTINCT unit.siren ORDER BY unit.siren) INTO registered
    FROM ingestion.legal_unit_observation AS unit WHERE unit.siren = ANY(affected);
    IF registered IS NOT NULL THEN
        PERFORM knowledge.refresh_organization_registrations(siren) FROM unnest(registered) AS siren
        WHERE EXISTS (
            SELECT FROM ingestion.organization_observation AS org
            WHERE org.registry_identifiers @> ARRAY['siren:' || siren]
              AND org.organization_kind = 'administrative_service');
        WITH verified AS MATERIALIZED (
            SELECT observation_id, entity_id, siren FROM knowledge.verified_unit WHERE siren = ANY(registered)
        ), links AS MATERIALIZED (
            SELECT anchor.observation_id AS claim, member.observation_id AS decision, anchor.entity_id AS claimant,
                   member.entity_id AS subject, anchor.siren
            FROM verified AS anchor
            CROSS JOIN LATERAL (
                SELECT observation_id, entity_id FROM knowledge.organization_siren
                WHERE registry_identifiers @> ARRAY['siren:' || anchor.siren]
                  AND siren = anchor.siren AND purpose = 'identity'
                OFFSET 0
            ) AS member
        ), removed AS (
            UPDATE knowledge.identity_candidate AS link SET state = 'superseded', evaluated_at = clock_timestamp()
            WHERE link.method = 'exact_legal_unit_siren' AND link.rule_version = 1 AND link.state = 'confirmed'
              AND link.reference_id = ANY(registered)
              AND NOT EXISTS (SELECT FROM links WHERE (claim, decision) =
                  (link.claim_observation_id, link.decision_observation_id))
        )
        INSERT INTO knowledge.identity_candidate AS link
            (claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, rule_version, state, method)
        SELECT claim, decision, claimant, subject, siren, 1, 'confirmed', 'exact_legal_unit_siren' FROM links
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
        DO UPDATE SET state = 'confirmed', evaluated_at = clock_timestamp() WHERE link.state = 'superseded';
    END IF;

    -- Rebuild is local. A withdrawal can cancel work but cannot create a need.
    IF admitted IS NULL AND withdrawal_kind IS NULL THEN
        RETURN;
    END IF;
    WITH support AS MATERIALIZED (
        SELECT DISTINCT ON (entry.siren) entry.siren, entry.document_id, event.event_id,
               bool_or(entry.batch_id = admitted) OVER (PARTITION BY entry.siren) AS arrived
        FROM unnest(affected) AS key
        CROSS JOIN LATERAL (
            SELECT siren, batch_id, document_id, observation_id FROM knowledge.organization_siren
            WHERE registry_identifiers @> ARRAY['siren:' || key]
              AND siren = key AND purpose IN ('registration', 'identity')
            OFFSET 0
        ) AS entry
        JOIN events.event_journal AS event ON event.import_id = entry.batch_id
        ORDER BY entry.siren, entry.document_id, entry.observation_id
    ), stopped AS (
        UPDATE knowledge.enrichment_request AS existing
        SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
        WHERE existing.kind = 'entreprises' AND existing.admission_event_id IS NOT NULL
          AND existing.request_key = ANY(affected) AND existing.outcome IS DISTINCT FROM 'withdrawn'
          AND (NOT EXISTS (SELECT FROM support WHERE siren = existing.request_key)
               OR (withdrawal_kind IS NOT NULL AND EXISTS (
                   SELECT FROM knowledge.legal_unit_stock(existing.request_key) WHERE outcome = 'withdrawn')))
    )
    INSERT INTO knowledge.enrichment_request AS existing
        (kind, request_key, input_revision, priority, admission_event_id, next_attempt_at, outcome)
    SELECT 'entreprises', support.siren, support.document_id, 20, support.event_id,
           CASE WHEN stock.outcome IS NULL THEN statement_timestamp() ELSE stock.valid_until END, stock.outcome
    FROM support LEFT JOIN LATERAL knowledge.legal_unit_stock(support.siren) AS stock ON true
    WHERE support.arrived
    ORDER BY support.siren
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
        next_attempt_at = CASE WHEN existing.outcome IN ('withdrawn', 'unattested') OR EXCLUDED.outcome = 'withdrawn'
                               THEN EXCLUDED.next_attempt_at
                               ELSE greatest(existing.next_attempt_at, EXCLUDED.next_attempt_at) END,
        outcome = EXCLUDED.outcome, attempts = 0, lease_token = NULL, lease_expires_at = NULL
    WHERE (existing.lease_token IS NULL OR existing.lease_expires_at <= statement_timestamp())
      AND existing.continuation IS NULL
      AND (existing.outcome IN ('withdrawn', 'unattested') OR existing.admission_event_id IS NULL);
END;
$$;
