CREATE OR REPLACE VIEW ingestion.active_public_contract_evidence AS
SELECT contract.observation_id, contract.batch_id, contract.contract_key, contract.version_key, contract.market_id,
       contract.buyer_siret, contract.buyer_identifier_valid, contract.provider, contract.nature, contract.subject,
       contract.cpv, contract.procedure, contract.notification_date, contract.publication_date, contract.amount,
       contract.duration_months, evidence.locator, batch.document_id, batch.publication_scope, batch.revision,
       evidence.external_id AS observation_key
FROM ingestion.public_contract_observation AS contract
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id AND batch.source = 'decp'
CROSS JOIN LATERAL (
    SELECT FROM ingestion.source_scope AS accepted
    JOIN knowledge.scope_projection AS published USING (source, scope, revision)
    WHERE (accepted.source, accepted.scope, accepted.revision)
        = (batch.source, batch.publication_scope, batch.revision)
    LIMIT 1
) AS current
JOIN ingestion.public_observation AS evidence ON (evidence.id, evidence.batch_id) = (contract.observation_id, contract.batch_id)
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          contract.version_key, 'decp:organization:siret:' || contract.buyer_siret
      )
);

CREATE OR REPLACE VIEW ingestion.active_public_contract_party AS
SELECT party.*, evidence.document_id, evidence.buyer_siret, evidence.buyer_identifier_valid
FROM ingestion.public_contract_party AS party
JOIN ingestion.active_public_contract_evidence AS evidence USING (observation_id, batch_id)
LEFT JOIN ingestion.public_contract_modification AS modification
    ON (modification.observation_id, modification.modification_key) = (party.observation_id, party.modification_key)
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          party.observation_key, party.identifier_key, party.modification_key,
          party.contract_key || ':modification:' || modification.number,
          evidence.observation_key || ':modification:' || modification.modification_ordinal
      )
);

-- A declared identifier remains citable after its legal link is withdrawn.
-- Never use a withdrawn SIREN or a retired document-specific record for matching.
CREATE VIEW ingestion.contract_party_status AS
WITH documents AS MATERIALIZED (
    SELECT id, ingestion.legacy_public_document_key(source, external_id, version, sha256) AS legacy_key
    FROM ingestion.document WHERE source = 'decp'
), unavailable AS MATERIALIZED (
    SELECT siren FROM read_model.legal_unit_status WHERE outcome IN ('restricted', 'outside-scope')
)
SELECT party.*, link.allowed, EXISTS (SELECT FROM unavailable WHERE siren = party.siren) AS restricted
FROM ingestion.active_public_contract_party AS party
JOIN documents AS document ON document.id = party.document_id
CROSS JOIN LATERAL (
    SELECT NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS retired
        WHERE retired.source = 'decp' AND retired.scope = 'observation'
          AND retired.external_id IN (party.siren, party.identifier_key || ':' || document.legacy_key)
    ) AS allowed OFFSET 0
) AS link
WHERE NOT party.buyer_identifier_valid OR party.siren = left(party.buyer_siret, 9)
   OR NOT EXISTS (SELECT FROM unavailable WHERE siren = left(party.buyer_siret, 9));

CREATE OR REPLACE VIEW read_model.public_contract_party AS
SELECT party.observation_id, party.batch_id, party.contract_key, party.version_key,
       party.party_ordinal, party.modification_key, party.role, party.identifier_type, party.identifier,
       party.identifier_valid, CASE WHEN party.allowed THEN party.siren END AS siren,
       CASE WHEN party.allowed THEN party.siret END AS siret, party.locator, party.observation_key, party.identifier_key
FROM ingestion.contract_party_status AS party
WHERE NOT party.restricted;

CREATE OR REPLACE VIEW knowledge.directory_sponsor AS
SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, 20 AS priority
FROM knowledge.organization_siren WHERE purpose IN ('registration', 'identity')
UNION ALL
SELECT 'lobbying', batch_id, document_id, observation_id, identifier, ARRAY['siren:' || identifier], 15
FROM read_model.lobbying_client_siren
UNION ALL
SELECT 'decp', party.batch_id, party.document_id, party.observation_id, party.siren,
       ARRAY['siren:' || party.siren], 10
FROM ingestion.contract_party_status AS party
WHERE party.identifier_valid AND party.siren IS NOT NULL AND party.allowed
  -- A non-public response can be renewed on an existing request. Never discover other firms through a restricted buyer.
  AND (NOT party.restricted OR EXISTS (
      SELECT FROM knowledge.enrichment_request AS request
      WHERE request.kind = 'entreprises' AND request.request_key = party.siren
        AND (request.admission_event_id IS NOT NULL OR request.outcome IN ('restricted', 'outside-scope'))
  ))
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.document AS document ON document.id = linked.document_id
      WHERE linked.observation_id = party.observation_id AND document.source <> 'decp'
  );

DROP FUNCTION knowledge.request_legal_units(uuid, text);
CREATE FUNCTION knowledge.request_legal_units(edition uuid, target text, holders text[] DEFAULT NULL) RETURNS void
LANGUAGE sql SET jit = off SET plan_cache_mode = force_custom_plan AS $$
    WITH support AS MATERIALIZED (
        SELECT DISTINCT ON (siren) siren, document_id, priority, event.event_id
        FROM knowledge.directory_sponsor AS sponsor
        JOIN events.event_journal AS event ON event.import_id = sponsor.batch_id
        WHERE sponsor.batch_id = edition OR (siren = target AND registry_identifiers @> ARRAY['siren:' || target])
           OR (holders IS NOT NULL AND sponsor.source = 'decp' AND siren = ANY(holders))
        ORDER BY siren, priority DESC, document_id, observation_id
    )
    INSERT INTO knowledge.enrichment_request AS existing
        (kind, request_key, input_revision, priority, admission_event_id, next_attempt_at, outcome)
    SELECT 'entreprises', support.siren, support.document_id, support.priority, support.event_id,
           CASE WHEN stock.outcome IS NULL THEN statement_timestamp() ELSE stock.valid_until END, stock.outcome
    FROM support
    LEFT JOIN LATERAL knowledge.legal_unit_stock(CASE
        WHEN support.siren IN (SELECT scope FROM ingestion.source_scope WHERE source = 'entreprises')
          OR support.siren IN (SELECT right(external_id, 9) FROM ingestion.withdrawal WHERE source = 'entreprises')
        THEN support.siren END) AS stock ON true
    ORDER BY support.siren
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
        priority = greatest(existing.priority, EXCLUDED.priority),
        next_attempt_at = CASE WHEN existing.outcome IN ('withdrawn', 'unattested') OR EXCLUDED.outcome = 'withdrawn'
                               THEN EXCLUDED.next_attempt_at
                               ELSE greatest(existing.next_attempt_at, EXCLUDED.next_attempt_at) END,
        outcome = CASE WHEN existing.next_attempt_at > statement_timestamp() AND existing.outcome = 'no-result'
                            AND EXCLUDED.outcome IS NULL THEN existing.outcome ELSE EXCLUDED.outcome END,
        attempts = CASE WHEN existing.admission_event_id IS NULL AND existing.outcome IS NULL AND EXCLUDED.outcome IS NULL
                        THEN existing.attempts ELSE 0 END,
        lease_token = NULL, lease_expires_at = NULL
    WHERE (existing.lease_token IS NULL OR existing.lease_expires_at <= statement_timestamp())
      AND existing.continuation IS NULL
      AND (existing.outcome IN ('withdrawn', 'unattested') OR existing.admission_event_id IS NULL
           OR (existing.next_attempt_at IS NULL AND existing.outcome IN ('provider-error', 'rate-limited', 'inconclusive'))
           OR existing.lease_expires_at <= statement_timestamp());
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_legal_units(batches uuid[], admitted uuid,
    withdrawal_kind text DEFAULT NULL, withdrawal_key text DEFAULT NULL) RETURNS void
LANGUAGE plpgsql SET jit = off SET plan_cache_mode = force_custom_plan
AS $function$
DECLARE
    affected text[];
    registered text[];
    holders text[];
    contracts boolean;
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
    contracts := EXISTS (SELECT FROM ingestion.public_contract_observation WHERE batch_id = ANY(batches));
    IF affected IS NULL AND NOT contracts THEN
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
    -- Contract roles sponsor a register request, never a claim of identity.
    IF contracts THEN
        -- A retired key is already absent from the public roles. Recover the SIRENs it supported.
        WITH editions AS MATERIALIZED (
            SELECT batch.id, doc.external_id,
                   ingestion.legacy_public_document_key(doc.source, doc.external_id, doc.version, doc.sha256) AS legacy_key
            FROM ingestion.batch AS batch JOIN ingestion.document AS doc ON doc.id = batch.document_id
            WHERE batch.id = ANY(batches)
        )
        SELECT affected || array_agg(DISTINCT party.siren) INTO affected
        FROM ingestion.public_contract_party AS party
        JOIN ingestion.observation AS proof ON proof.id = party.observation_id
        JOIN ingestion.public_contract_observation AS market ON market.observation_id = party.observation_id
        JOIN editions AS doc ON doc.id = party.batch_id
        LEFT JOIN ingestion.public_contract_modification AS modification
            ON (modification.observation_id, modification.modification_key) = (party.observation_id, party.modification_key)
        WHERE party.batch_id = ANY(batches) AND party.identifier_valid AND party.siren IS NOT NULL AND (
            withdrawal_kind IS NULL AND party.batch_id IS DISTINCT FROM admitted
            OR withdrawal_kind = 'document' AND withdrawal_key = doc.external_id
            OR withdrawal_kind = 'observation' AND withdrawal_key IN (
                proof.external_id, party.contract_key, party.version_key, 'decp:organization:siret:' || market.buyer_siret,
                party.observation_key, party.identifier_key, party.siren, party.identifier_key || ':' || doc.legacy_key,
                party.modification_key, party.contract_key || ':modification:' || modification.number,
                proof.external_id || ':modification:' || modification.modification_ordinal
            )
        );
    ELSIF admitted IS NOT NULL AND registered IS NOT NULL THEN
        -- A restriction in either edition changes which holders the buyer can attest.
        SELECT array_agg(DISTINCT holder.siren) INTO holders
        FROM ingestion.legal_unit_observation AS unit
        JOIN ingestion.public_contract_party AS buyer ON buyer.siren = unit.siren AND buyer.role = 'buyer'
        JOIN ingestion.public_contract_party AS holder ON holder.observation_id = buyer.observation_id
        WHERE unit.batch_id = ANY(batches) AND unit.outcome IN ('restricted', 'outside-scope')
          AND holder.role = 'holder' AND holder.siren <> buyer.siren;
        affected := affected || holders;
    END IF;

    -- Losing every sponsor invalidates a lease, even before a pending worker wakes up.
    UPDATE knowledge.enrichment_request AS existing
    SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
    WHERE existing.kind = 'entreprises' AND existing.admission_event_id IS NOT NULL
      AND existing.request_key = ANY(affected) AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND (NOT CASE WHEN cardinality(affected) = 1
                    THEN EXISTS (SELECT FROM knowledge.directory_sponsor WHERE siren = existing.request_key)
                    ELSE existing.request_key IN (
                        SELECT DISTINCT siren FROM knowledge.directory_sponsor
                        WHERE (withdrawal_kind IS DISTINCT FROM 'observation' AND holders IS NULL) OR siren = ANY(affected)
                    ) END
           OR (withdrawal_kind IS NOT NULL AND EXISTS (
               SELECT FROM ingestion.legal_unit_observation WHERE batch_id = ANY(batches)) AND EXISTS (
               SELECT FROM knowledge.legal_unit_stock(existing.request_key) WHERE outcome = 'withdrawn')));

    IF admitted IS NOT NULL AND NOT registry THEN
        PERFORM knowledge.request_legal_units(CASE WHEN holders IS NULL THEN admitted END, NULL, holders);
    END IF;
END;
$function$;

CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawal(removed ingestion.withdrawal, include_direct boolean)
 RETURNS void
 LANGUAGE plpgsql
AS $function$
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
              AND removed.external_id = ANY(ingestion.edition_keys(
                document.source, document.external_id, document.version, document.sha256, document.url))
            UNION
            SELECT current.id, 'observation', proof.external_id
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM ingestion.document AS document
                JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
                WHERE removed.scope = 'document' AND document.source = removed.source
                  AND removed.external_id = ANY(ingestion.edition_keys(
                      document.source, document.external_id, document.version, document.sha256, document.url))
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
$function$;

-- Reuse the original event, including for previously imported scopes that already have a receipt.
SELECT knowledge.request_legal_units(batch.id, NULL)
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS published USING (source, scope, revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (accepted.source, accepted.scope, accepted.revision)
WHERE accepted.source = 'decp'
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
ORDER BY batch.revision;
