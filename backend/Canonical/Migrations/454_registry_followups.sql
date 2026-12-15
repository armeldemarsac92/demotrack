-- Preserve failed jobs and their original journal entries on restored databases.
CREATE TABLE IF NOT EXISTS knowledge.registry_followup (
    kind text PRIMARY KEY CHECK (kind IN ('directory', 'careers')),
    event_id uuid NOT NULL REFERENCES events.event_journal (event_id),
    other_inputs_changed boolean NOT NULL DEFAULT false,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    failed_at timestamptz,
    CHECK ((failed_at IS NOT NULL) = (attempts = 3))
);

CREATE VIEW knowledge.current_registry_event AS
SELECT event.event_id, event.import_id, event.revision
FROM events.event_journal AS event
JOIN knowledge.source_projection AS published USING (source, revision)
JOIN ingestion.batch AS batch ON batch.id = event.import_id
WHERE event.source = 'lobbying' AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = event.source
                  AND newer.publication_scope = '' AND newer.revision > event.revision);

-- Read either an indexed SIREN or the accredited organizations of one edition.
-- A client is evidence for a lookup, never evidence that it is the declarant.
DO $migration$
DECLARE
    sponsors text := $view$
        SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, 20 AS priority
        FROM knowledge.organization_siren WHERE purpose IN ('registration', 'identity')
    $view$;
BEGIN
    IF to_regclass('read_model.lobbying_client_siren') IS NOT NULL THEN
        EXECUTE $clients$
        CREATE OR REPLACE VIEW ingestion.active_lobbying_client_siren AS
        SELECT client.observation_id, client.batch_id, client.organization_key, client.identifier, client.is_former,
               client.client_name, proof.external_id, proof.locator, batch.document_id, batch.revision,
               declaration.observation_id AS registrant_observation_id
        FROM ingestion.lobbying_client_observation AS client
        JOIN ingestion.batch AS batch ON batch.id = client.batch_id AND batch.source = 'lobbying'
            AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
        JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (batch.source, batch.revision)
            AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
                            AND newer.publication_scope = '' AND newer.revision > batch.revision)
        JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, batch.document_id)
        JOIN ingestion.organization_observation AS declaration
            ON (declaration.batch_id, declaration.source_entity_id) = (client.batch_id, client.organization_key)
            AND declaration.organization_kind = 'registered_interest_organization'
        JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = declaration.observation_id AND batch_id = batch.id LIMIT 1
        ) AS registrant_proof
            ON registrant_proof.assertion_kind = 'declaration'
        JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = client.observation_id AND batch_id = batch.id LIMIT 1
        ) AS proof ON proof.assertion_kind = 'declaration'
        WHERE client.identifier_type = 'SIREN' AND ingestion.is_valid_siren(client.identifier)
          AND document.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND registrant_proof.external_id = client.organization_key AND registrant_proof.source_record_id = client.organization_key
          AND registrant_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND starts_with(proof.locator, registrant_proof.locator)
          AND substr(proof.locator, length(registrant_proof.locator) + 1) ~ '^\.clients\[[0-9]+\]$'
          AND proof.external_id = client.organization_key || ':client:SIREN:' || client.identifier
          AND proof.source_record_id = proof.external_id
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
              WHERE linked.observation_id IN (client.observation_id, declaration.observation_id)
          );
        $clients$;
        sponsors := sponsors || $view$
            UNION ALL
            SELECT 'lobbying', batch_id, document_id, observation_id, identifier, ARRAY['siren:' || identifier], 15
            FROM read_model.lobbying_client_siren
        $view$;
    END IF;
    EXECUTE 'CREATE VIEW knowledge.directory_sponsor AS ' || sponsors;
END;
$migration$;

CREATE FUNCTION knowledge.request_legal_units(edition uuid, target text) RETURNS void
LANGUAGE sql SET jit = off AS $$
    WITH support AS MATERIALIZED (
        SELECT DISTINCT ON (siren) siren, document_id, priority, event.event_id
        FROM knowledge.directory_sponsor AS sponsor
        JOIN events.event_journal AS event ON event.import_id = sponsor.batch_id
        WHERE sponsor.batch_id = edition OR (siren = target AND registry_identifiers @> ARRAY['siren:' || target])
        ORDER BY siren, priority DESC, document_id, observation_id
    )
    INSERT INTO knowledge.enrichment_request AS existing
        (kind, request_key, input_revision, priority, admission_event_id, next_attempt_at, outcome)
    SELECT 'entreprises', support.siren, support.document_id, support.priority, support.event_id,
           CASE WHEN stock.outcome IS NULL THEN statement_timestamp() ELSE stock.valid_until END, stock.outcome
    FROM support LEFT JOIN LATERAL knowledge.legal_unit_stock(support.siren) AS stock ON true
    ORDER BY support.siren
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
        priority = greatest(existing.priority, EXCLUDED.priority),
        next_attempt_at = CASE WHEN existing.outcome IN ('withdrawn', 'unattested') OR EXCLUDED.outcome = 'withdrawn'
                               THEN EXCLUDED.next_attempt_at
                               ELSE greatest(existing.next_attempt_at, EXCLUDED.next_attempt_at) END,
        outcome = EXCLUDED.outcome, attempts = 0, lease_token = NULL, lease_expires_at = NULL
    WHERE (existing.lease_token IS NULL OR existing.lease_expires_at <= statement_timestamp())
      AND existing.continuation IS NULL
      AND (existing.outcome IN ('withdrawn', 'unattested') OR existing.admission_event_id IS NULL
           OR (existing.next_attempt_at IS NULL AND existing.outcome IN ('provider-error', 'rate-limited', 'inconclusive'))
           OR existing.lease_expires_at <= statement_timestamp());
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_legal_units(batches uuid[], admitted uuid, withdrawal_kind text DEFAULT NULL::text, withdrawal_key text DEFAULT NULL::text)
 RETURNS void
 LANGUAGE plpgsql
AS $function$
DECLARE
    affected text[];
    registered text[];
    registry boolean;
BEGIN
    -- The admission event and both follow-ups commit with the projection.
    INSERT INTO knowledge.registry_followup AS pending (kind, event_id)
    SELECT kind, event_id FROM knowledge.current_registry_event
    CROSS JOIN (VALUES ('directory'), ('careers')) AS job(kind)
    WHERE import_id = admitted
    ON CONFLICT (kind) DO UPDATE SET event_id = EXCLUDED.event_id, attempts = 0,
        next_attempt_at = statement_timestamp(), failed_at = NULL
    WHERE pending.event_id <> EXCLUDED.event_id;
    registry := FOUND;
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
    -- A client or its declarant can be withdrawn independently. Recover
    -- their keys from the raw edition, even when both are already hidden.
    IF (registry OR withdrawal_kind IS NOT NULL)
       AND to_regclass('ingestion.lobbying_client_observation') IS NOT NULL THEN
        SELECT affected || array_agg(DISTINCT client.identifier) INTO affected
        FROM ingestion.lobbying_client_observation AS client
        JOIN ingestion.observation AS proof ON proof.id = client.observation_id
        JOIN ingestion.batch AS batch ON batch.id = client.batch_id
        JOIN ingestion.document AS doc ON doc.id = batch.document_id
        WHERE client.batch_id = ANY(batches) AND client.identifier_type = 'SIREN'
          AND (registry AND client.batch_id <> admitted
            OR withdrawal_kind = 'document' AND withdrawal_key = doc.external_id
            OR withdrawal_kind = 'observation' AND withdrawal_key IN
                (proof.external_id, proof.source_record_id, client.organization_key));
    END IF;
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

    -- Losing every sponsor invalidates a lease, even before a pending worker wakes up.
    IF admitted IS NULL AND withdrawal_kind IS NULL THEN
        RETURN;
    END IF;
    IF NOT registry AND registered IS NOT NULL AND to_regclass('knowledge.employer_affiliation_lookup') IS NOT NULL
       AND EXISTS (SELECT FROM ingestion.legal_unit_observation WHERE batch_id = ANY(batches)) THEN
        -- A legal proof can arrive after the directory job. Keep the original event
        -- and do not clear a terminal failure or interrupt a scheduled retry.
        INSERT INTO knowledge.registry_followup AS pending (kind, event_id, other_inputs_changed)
        SELECT 'careers', event_id, true FROM knowledge.current_registry_event
        WHERE EXISTS (
            SELECT FROM knowledge.lobbying_roster_names_for_sirens(registered) AS roster
            JOIN read_model.projected_identity AS applicant USING (normalized_name)
            WHERE applicant.kind = 'person' AND applicant.source = 'hatvp-mobility-opinions')
        ON CONFLICT (kind) DO UPDATE SET other_inputs_changed = true WHERE pending.event_id = EXCLUDED.event_id;
    END IF;
    UPDATE knowledge.enrichment_request AS existing
    SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
    WHERE existing.kind = 'entreprises' AND existing.admission_event_id IS NOT NULL
      AND existing.request_key = ANY(affected) AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND (NOT CASE WHEN registry OR (withdrawal_kind = 'document' AND EXISTS (
                        SELECT FROM ingestion.batch WHERE id = ANY(batches) AND source = 'lobbying'))
                    THEN existing.request_key IN (SELECT siren FROM knowledge.directory_sponsor)
                    ELSE ingestion.legal_unit_has_directory_attestation(existing.request_key) END
           OR (withdrawal_kind IS NOT NULL AND EXISTS (
               SELECT FROM knowledge.legal_unit_stock(existing.request_key) WHERE outcome = 'withdrawn')));

    IF admitted IS NOT NULL AND NOT registry THEN
        PERFORM knowledge.request_legal_units(admitted, NULL);
    END IF;
END;
$function$;

-- The current and previous editions share the same mandate reconciler.
-- An archive can also carry prior documentary decisions and independent
-- employer evidence. Validate those witnesses before reopening any request.
CREATE FUNCTION knowledge.recheck_registry_careers(edition uuid) RETURNS boolean
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_mandates(ARRAY[edition]);
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN true;
    END IF;
    IF knowledge.lobbying_career_publication_pending() THEN
        RETURN false;
    END IF;
    PERFORM knowledge.rebuild_lobbying_proofs(source)
    FROM (SELECT DISTINCT owner.source FROM knowledge.identity_candidate AS link
          JOIN knowledge.identity AS owner ON owner.id = link.claimant_id
          WHERE link.method = 'documented_lobbying_career' AND link.state = 'confirmed') AS holders;
    -- Stage only the two keys needed to distinguish a supported role from an
    -- unverified lead. A confirmed identity alone does not establish a role.
    CREATE TEMP TABLE registry_roles ON COMMIT DROP AS
    SELECT planned_position_observation_id AS planned_role,
           (proof).registry_position_observation_id AS registry_position_proof
    FROM knowledge.lobbying_recent_mobility_candidates();
    RETURN NOT knowledge.lobbying_career_publication_pending();
END;
$$;

CREATE FUNCTION knowledge.request_registry_employers(edition uuid, admission uuid) RETURNS boolean
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF to_regclass('knowledge.employer_affiliation_lookup') IS NULL THEN
        RETURN true;
    END IF;
    WITH needs AS MATERIALIZED (
        SELECT lead.request_key, lead.registry_document_id,
               ARRAY[lead.planned_role, lead.registry_organization_proof, lead.registry_position_proof,
                     lead.legal_organization_observation_id] AS proofs
        FROM knowledge.employer_affiliation_lookup AS lead
        JOIN ingestion.observation AS witness ON witness.id = lead.registry_position_proof AND witness.batch_id = edition
        WHERE lead.legal_organization_observation_id IS NOT NULL AND NOT EXISTS (
            SELECT FROM pg_temp.registry_roles AS supported
            WHERE (supported.planned_role, supported.registry_position_proof) =
                  (lead.planned_role, lead.registry_position_proof))
    ), groups AS (
        SELECT request_key, max(registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint
        FROM needs GROUP BY request_key
    )
    INSERT INTO knowledge.enrichment_request AS existing
        (kind, request_key, input_revision, priority, documentary_input, admission_event_id, next_attempt_at)
    SELECT 'employer-affiliation', request_key, document_id, 90, fingerprint, admission, statement_timestamp()
    FROM groups ORDER BY request_key
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, priority = EXCLUDED.priority,
        documentary_input = EXCLUDED.documentary_input, documentary_generation = existing.documentary_generation + 1,
        admission_event_id = EXCLUDED.admission_event_id, attempts = 0, outcome = NULL, next_attempt_at = statement_timestamp()
    WHERE existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input
      AND existing.outcome IS DISTINCT FROM 'withdrawn' AND existing.lease_token IS NULL;
    RETURN NOT knowledge.lobbying_career_publication_pending();
END;
$$;
