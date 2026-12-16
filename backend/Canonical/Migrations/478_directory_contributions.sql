-- One row per current proof. Validity, expiry, withdrawals and visibility stay
-- with the family that verifies the proof. A refresh is not a publication right.
CREATE VIEW knowledge.organization_contribution AS
SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, 20 AS priority,
       true AS can_request, true AS can_publish, source IN ('dila', 'lobbying') AS can_review_rne,
       false AS on_buyer_change
FROM knowledge.organization_siren
WHERE purpose IN ('registration', 'identity');

CREATE VIEW knowledge.contract_contribution AS
SELECT 'decp' AS source, party.batch_id, party.document_id, party.observation_id, party.siren,
       ARRAY['siren:' || party.siren] AS registry_identifiers, 10 AS priority,
       -- A restricted party can renew an existing request, never reveal a new one.
       NOT party.restricted OR EXISTS (
           SELECT FROM knowledge.enrichment_request AS request
           WHERE request.kind = 'entreprises' AND request.request_key = party.siren
             AND (request.admission_event_id IS NOT NULL OR request.outcome IN ('restricted', 'outside-scope'))
       ) AS can_request,
       NOT party.restricted AND NOT EXISTS (
           SELECT FROM ingestion.observation_document AS linked
           JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
           WHERE linked.observation_id = party.observation_id
       ) AS can_publish,
       true AS can_review_rne, true AS on_buyer_change
FROM ingestion.contract_party_status AS party
WHERE party.identifier_valid AND party.siren IS NOT NULL AND party.allowed
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.document AS document ON document.id = linked.document_id
      WHERE linked.observation_id = party.observation_id AND document.source <> 'decp'
  );

CREATE VIEW knowledge.municipal_contribution AS
SELECT 'hatvp' AS source, mandate.batch_id, batch.document_id, mandate.position_observation_id AS observation_id,
       mandate.siren, ARRAY['siren:' || mandate.siren] AS registry_identifiers, 30 AS priority,
       true AS can_request, EXISTS (
           SELECT FROM ingestion.source_scope AS accepted
           JOIN ingestion.batch AS edition ON (edition.source, edition.publication_scope, edition.revision) =
               (accepted.source, accepted.scope, accepted.revision)
           JOIN ingestion.legal_unit_observation AS unit ON (unit.batch_id, unit.siren) = (edition.id, mandate.siren)
           WHERE (accepted.source, accepted.scope) = ('entreprises', mandate.siren)
             AND unit.outcome = 'checked' AND unit.legal_form = '7210'
             AND unit.administrative_state = 'A' AND unit.created_on <= mandate.starts_on
       ) AS can_publish, false AS can_review_rne, false AS on_buyer_change
FROM ingestion.verified_hatvp_municipal_mandate AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id;

-- The client and corporate mandate views already expose their verified
-- evidence. Only the origin, priority and capabilities are constants here.
CREATE VIEW knowledge.directory_contribution AS
SELECT * FROM knowledge.organization_contribution
UNION ALL
SELECT 'lobbying', batch_id, document_id, observation_id, identifier,
       ARRAY['siren:' || identifier], 15,
       true AS can_request, true AS can_publish, false AS can_review_rne, false AS on_buyer_change
FROM read_model.lobbying_client_siren
UNION ALL
SELECT 'bodacc', batch_id, document_id, position_observation_id, siren,
       ARRAY['siren:' || siren], 20,
       true AS can_request, true AS can_publish, true AS can_review_rne, false AS on_buyer_change
FROM ingestion.verified_bodacc_mandate
UNION ALL SELECT * FROM knowledge.municipal_contribution
UNION ALL SELECT * FROM knowledge.contract_contribution;

CREATE OR REPLACE VIEW knowledge.directory_sponsor AS
SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, priority, on_buyer_change
FROM knowledge.directory_contribution
WHERE can_request;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan SET jit = off AS $$
BEGIN
    -- Probe the indexed direct identifier first. It uses exactly the same publication
    -- right and avoids starting the full plan for each organization on a page.
    IF EXISTS (
        SELECT FROM knowledge.organization_contribution
        WHERE siren = requested_siren AND registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND can_publish
    ) THEN RETURN true; END IF;
    RETURN EXISTS (
        SELECT FROM knowledge.directory_contribution
        WHERE siren = requested_siren AND registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND can_publish
    );
END;
$$;

CREATE OR REPLACE FUNCTION ingestion.rne_scope_has_evidence(siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan SET jit = off AS $$
BEGIN
    RETURN NOT EXISTS (
        SELECT FROM read_model.legal_unit_status AS legal
        WHERE legal.siren = $1 AND legal.outcome IN ('restricted', 'outside-scope')
    ) AND EXISTS (
        SELECT FROM knowledge.directory_contribution AS proof
        WHERE proof.siren = $1 AND proof.registry_identifiers @> ARRAY['siren:' || $1]
          AND proof.can_publish AND proof.can_review_rne
    );
END;
$$;

-- Restored databases already consult the public function through read_model.legal_unit.
DO $migration$
BEGIN
    IF to_regclass('read_model.legal_unit') IS NOT NULL THEN RETURN; END IF;

    CREATE OR REPLACE VIEW read_model.verified_legal_unit_registration AS
    SELECT unit.siren, entry.entity_id, entry.display_name, unit.legal_form, unit.activity_code,
           unit.administrative_state, unit.created_on, unit.closed_on, unit.headquarters_siret,
           proof.id AS observation_id, proof.external_id, proof.locator, entry.source, entry.revision,
           document.producer, document.external_id AS document_key, document.version AS document_version,
           document.url AS document_url, document.sha256 AS document_sha256, document.collected_at
    FROM ingestion.legal_unit_observation AS unit
    JOIN ingestion.batch AS batch ON batch.id = unit.batch_id
    JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
        (batch.source, batch.publication_scope, batch.revision)
    JOIN knowledge.scope_projection AS current ON (current.source, current.scope, current.revision) =
        (accepted.source, accepted.scope, accepted.revision)
    JOIN ingestion.document AS document ON document.id = batch.document_id
    JOIN ingestion.organization_observation AS detail ON detail.batch_id = unit.batch_id
    JOIN read_model.projected_identity AS entry ON entry.observation_id = detail.observation_id
    CROSS JOIN LATERAL (
        SELECT * FROM ingestion.public_observation AS proof
        WHERE (proof.id, proof.batch_id) = (entry.observation_id, unit.batch_id)
        LIMIT 1
    ) AS proof
    WHERE unit.outcome = 'checked' AND batch.source = 'entreprises' AND entry.source = batch.source
      AND accepted.scope = unit.siren AND entry.revision = batch.revision AND detail.siren_evidence = 'Register'
      AND detail.registry_identifiers = ARRAY['siren:' || unit.siren]
      AND entry.source_entity_id = 'entreprises:siren:' || unit.siren
      AND proof.assertion_kind = 'official_record' AND proof.locator = '$.results[0]'
      AND proof.external_id = entry.source_entity_id AND proof.source_record_id = proof.external_id
      AND document.url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || unit.siren
      AND ingestion.legal_unit_has_public_attestation(unit.siren);
END;
$migration$;

DROP FUNCTION ingestion.legal_unit_has_directory_attestation(text);
DROP FUNCTION IF EXISTS ingestion.legal_unit_has_attestation(text);

CREATE OR REPLACE FUNCTION knowledge.request_legal_units(edition uuid, target text, holders text[] DEFAULT NULL) RETURNS void
LANGUAGE sql SET jit = off SET plan_cache_mode = force_custom_plan AS $$
    WITH support AS MATERIALIZED (
        SELECT DISTINCT ON (siren) siren, document_id, priority, event.event_id
        FROM knowledge.directory_sponsor AS sponsor
        JOIN events.event_journal AS event ON event.import_id = sponsor.batch_id
        WHERE sponsor.batch_id = edition OR (siren = target AND registry_identifiers @> ARRAY['siren:' || target])
           OR (holders IS NOT NULL AND sponsor.on_buyer_change AND siren = ANY(holders))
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
