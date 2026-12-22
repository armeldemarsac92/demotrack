-- The register backfill reads these claims in the same migration transaction.
ANALYZE ingestion.organization_siren_claim;
ANALYZE ingestion.organization_lookup_number;
ANALYZE ingestion.organization_identifier_origin;
ANALYZE ingestion.lobbying_client_siren_claim;
ANALYZE ingestion.public_contract_withdrawal_alias;

CREATE TABLE knowledge.legal_unit_selection (
    siren text PRIMARY KEY,
    observation_id bigint NOT NULL UNIQUE REFERENCES ingestion.organization_siren_claim ON DELETE CASCADE
);

CREATE TABLE knowledge.legal_unit_support (
    siren text NOT NULL REFERENCES knowledge.legal_unit_selection ON DELETE CASCADE,
    batch_id uuid NOT NULL REFERENCES ingestion.batch ON DELETE CASCADE,
    document_id bigint NOT NULL REFERENCES ingestion.document ON DELETE CASCADE,
    observation_id bigint NOT NULL REFERENCES ingestion.observation ON DELETE CASCADE,
    PRIMARY KEY (siren, batch_id, document_id, observation_id)
);

CREATE INDEX legal_unit_support_batch ON knowledge.legal_unit_support (batch_id);

CREATE TABLE knowledge.biography_siren (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    siren text NOT NULL
);

CREATE INDEX biography_siren_number ON knowledge.biography_siren(siren);

-- A restriction is effective at admission for every typed register.
CREATE OR REPLACE VIEW read_model.legal_unit_status AS
SELECT detail.siren, detail.outcome
FROM ingestion.source_scope accepted
JOIN ingestion.batch batch ON (batch.source, batch.publication_scope, batch.revision) =
                              (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.legal_unit_observation detail ON (detail.batch_id, detail.siren) = (batch.id, accepted.scope);

-- Keys and their roles have already been checked when the observations
-- were admitted. Only the current receipt and its effective document count.
CREATE VIEW knowledge.direct_organization_siren AS
SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
       coalesce(linked.document_id, b.document_id) AS document_id, b.id AS batch_id,
       claim.siren, o.registry_identifiers, claim.purpose
FROM ingestion.organization_siren_claim claim
JOIN ingestion.organization_observation o USING (observation_id)
JOIN read_model.projected_identity entry USING (observation_id)
JOIN knowledge.identity recorded ON (recorded.id, recorded.source, recorded.kind, recorded.source_entity_id) =
    (entry.entity_id, entry.source, entry.kind, entry.source_entity_id)
JOIN ingestion.batch b ON (b.id, b.source, b.revision, b.document_id) =
    (o.batch_id, entry.source, entry.revision, entry.document_id)
LEFT JOIN ingestion.observation_document linked USING (observation_id)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation WHERE id = o.observation_id AND batch_id = b.id LIMIT 1
) proof
WHERE entry.kind = 'organization' AND entry.source_entity_id = o.source_entity_id
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = linked.document_id)
  AND NOT EXISTS (
      SELECT FROM read_model.legal_unit_status blocked
      WHERE claim.purpose = 'register' AND blocked.siren = claim.siren
        AND blocked.outcome IN ('restricted', 'outside-scope'))
  AND ((claim.purpose = 'register' AND EXISTS (
          SELECT FROM ingestion.source_scope accepted JOIN knowledge.scope_projection projected USING (source, scope, revision)
          WHERE (accepted.source, accepted.scope, accepted.revision) = (b.source, b.publication_scope, b.revision)))
       OR (b.publication_scope = '' AND b.publication_mode = 'snapshot' AND EXISTS (
           SELECT FROM knowledge.source_projection current
           WHERE current.source = b.source AND current.revision = b.revision
             AND NOT EXISTS (SELECT FROM ingestion.batch newer
                             WHERE newer.source = b.source AND newer.publication_scope = '' AND newer.revision > b.revision)
       )));

CREATE OR REPLACE VIEW knowledge.organization_siren AS
SELECT * FROM knowledge.direct_organization_siren
UNION ALL
SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
       coalesce(linked.document_id, entry.document_id), o.batch_id, supported.siren,
       ARRAY['siren:' || supported.siren], 'identity'
FROM knowledge.biography_siren supported
JOIN ingestion.organization_observation o USING (observation_id)
JOIN read_model.projected_identity entry USING (observation_id)
JOIN ingestion.public_observation proof ON proof.id = o.observation_id
LEFT JOIN ingestion.observation_document linked ON linked.observation_id = o.observation_id
WHERE entry.kind = 'organization' AND entry.source_entity_id = o.source_entity_id
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = linked.document_id)
  AND EXISTS (
      SELECT FROM ingestion.verified_biography_organization evidence
      WHERE (evidence.batch_id, evidence.organization_key, evidence.siren) =
            (o.batch_id, o.source_entity_id, supported.siren));

CREATE OR REPLACE VIEW knowledge.organization_contribution AS
SELECT claim.source, claim.batch_id, claim.document_id, claim.observation_id,
       claim.siren, claim.registry_identifiers, 20 AS priority, true AS can_request, true AS can_publish,
       o.organization_kind IN ('administrative_service', 'registered_interest_organization') AS can_review_rne,
       false AS on_buyer_change
FROM knowledge.organization_siren claim
JOIN ingestion.organization_observation o USING (observation_id)
WHERE claim.purpose IN ('registration', 'identity');

CREATE OR REPLACE VIEW knowledge.municipal_contribution AS
SELECT batch.source, mandate.batch_id, batch.document_id, mandate.position_observation_id AS observation_id,
       mandate.siren, ARRAY['siren:' || mandate.siren] AS registry_identifiers, 30 AS priority,
       true AS can_request, EXISTS (
           SELECT FROM ingestion.source_scope AS accepted
           JOIN ingestion.batch AS edition ON (edition.source, edition.publication_scope, edition.revision) =
               (accepted.source, accepted.scope, accepted.revision)
           JOIN ingestion.legal_unit_observation AS unit ON (unit.batch_id, unit.siren) = (edition.id, mandate.siren)
           WHERE accepted.scope = mandate.siren
             AND unit.outcome = 'checked' AND unit.legal_form = '7210'
             AND unit.administrative_state = 'A' AND unit.created_on <= mandate.starts_on
       ) AS can_publish, false AS can_review_rne, false AS on_buyer_change
FROM ingestion.verified_hatvp_municipal_mandate AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id;

CREATE OR REPLACE VIEW knowledge.directory_contribution AS
SELECT * FROM knowledge.organization_contribution
UNION ALL
SELECT source, batch_id, document_id, observation_id, identifier,
       ARRAY['siren:' || identifier], 15,
       true AS can_request, true AS can_publish, false AS can_review_rne, false AS on_buyer_change
FROM read_model.lobbying_client_siren
UNION ALL
SELECT edition.source, mandate.batch_id, mandate.document_id, mandate.position_observation_id, mandate.siren,
       ARRAY['siren:' || siren], 20,
       true AS can_request, true AS can_publish, true AS can_review_rne, false AS on_buyer_change
FROM ingestion.verified_bodacc_mandate mandate JOIN ingestion.batch edition ON edition.id = mandate.batch_id
UNION ALL SELECT * FROM knowledge.municipal_contribution
UNION ALL SELECT * FROM knowledge.contract_contribution;

CREATE VIEW read_model.legal_unit_record AS
SELECT unit.siren, entry.entity_id, entry.display_name, unit.legal_form, unit.activity_code,
       unit.administrative_state, unit.created_on, unit.closed_on, unit.headquarters_siret,
       proof.id AS observation_id, proof.external_id, proof.locator, entry.source, entry.revision,
       doc.producer, doc.external_id AS document_key, doc.version AS document_version,
       doc.url AS document_url, doc.sha256 AS document_sha256, doc.collected_at
FROM ingestion.legal_unit_observation unit
JOIN ingestion.organization_observation o ON o.batch_id = unit.batch_id
JOIN ingestion.organization_siren_claim claim ON claim.observation_id = o.observation_id AND claim.siren = unit.siren
JOIN read_model.projected_identity entry ON entry.observation_id = claim.observation_id
JOIN ingestion.observation proof ON proof.id = claim.observation_id
CROSS JOIN LATERAL (
    SELECT document_id FROM knowledge.direct_organization_siren reference
    WHERE (reference.observation_id, reference.siren, reference.purpose) = (claim.observation_id, unit.siren, 'register')
    LIMIT 1
) receipt
JOIN ingestion.document doc ON doc.id = receipt.document_id
WHERE claim.purpose = 'register' AND unit.outcome = 'checked';

CREATE OR REPLACE VIEW read_model.verified_legal_unit_registration AS
SELECT unit.* FROM knowledge.legal_unit_selection selected
JOIN read_model.legal_unit_record unit USING (siren, observation_id)
WHERE EXISTS (SELECT FROM knowledge.directory_contribution sponsor
              WHERE sponsor.siren = unit.siren AND sponsor.can_publish
                AND sponsor.registry_identifiers @> ARRAY['siren:' || unit.siren] OFFSET 0);

CREATE OR REPLACE VIEW knowledge.verified_unit AS
SELECT * FROM read_model.verified_legal_unit_registration;

-- A service registration is already an eligible reason to publish the
-- unit. Recheck that exact service and the unique register observation.
CREATE OR REPLACE VIEW read_model.organization_registration AS
SELECT edge.edge_id, edge.organization_id, edge.legal_unit_id, edge.siren,
       edge.organization_observation_id, edge.legal_unit_observation_id
FROM knowledge.organization_registration edge
JOIN knowledge.legal_unit_selection selected ON
    (selected.siren, selected.observation_id) = (edge.siren, edge.legal_unit_observation_id)
WHERE EXISTS (
    SELECT FROM knowledge.direct_organization_siren service
    WHERE (service.entity_id, service.observation_id, service.siren, service.purpose) =
          (edge.organization_id, edge.organization_observation_id, edge.siren, 'registration') OFFSET 0)
  AND EXISTS (
    SELECT FROM read_model.legal_unit_record unit
    WHERE (unit.entity_id, unit.observation_id, unit.siren) =
          (edge.legal_unit_id, edge.legal_unit_observation_id, edge.siren) OFFSET 0);

CREATE OR REPLACE VIEW knowledge.organization_registration_input AS
SELECT o.observation_id, o.batch_id, r.reference_id, r.is_primary
FROM ingestion.organization_registration r
JOIN ingestion.organization_observation o USING (observation_id)
UNION ALL
SELECT observation_id, batch_id, registry_identifiers[1], registry_authority
FROM ingestion.organization_observation
WHERE organization_kind = 'regional_council'
  AND cardinality(registry_identifiers) = 1 AND registry_identifiers[1] IS NOT NULL
UNION ALL
SELECT claim.observation_id, o.batch_id, claim.siren, claim.purpose IN ('register', 'candidate')
FROM ingestion.organization_siren_claim claim
JOIN ingestion.organization_observation o USING (observation_id)
UNION ALL
SELECT employer.observation_id, employer.batch_id, attestation.siren, false
FROM ingestion.biography_organization_attestation attestation
JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (p.batch_id, p.organization_key);

CREATE OR REPLACE VIEW knowledge.registration_input AS
SELECT p.observation_id, p.batch_id, r.reference_id
FROM ingestion.person_registration r JOIN ingestion.person_observation p USING (observation_id)
UNION ALL
SELECT observation_id, batch_id, reference_id FROM knowledge.organization_registration_input
UNION ALL
-- Restricted receipts carry no public organization key. They still change
-- the eligibility of registrations previously attested for this number.
SELECT org.observation_id, org.batch_id, receipt.siren
FROM ingestion.legal_unit_observation receipt
JOIN ingestion.organization_observation org ON org.batch_id = receipt.batch_id
WHERE receipt.outcome IN ('restricted', 'outside-scope')
UNION ALL
SELECT a.role_observation_id, p.batch_id, a.siren
FROM ingestion.biography_organization_attestation a
JOIN ingestion.position_observation p ON p.observation_id = a.role_observation_id;

CREATE OR REPLACE VIEW knowledge.registration_review_key AS
SELECT reference_id FROM knowledge.person_registration_review_key
UNION
SELECT r.reference_id
FROM knowledge.organization_registration_input r JOIN knowledge.maintained_batch b ON b.id = r.batch_id
GROUP BY r.reference_id
HAVING bool_or(r.is_primary) AND bool_or(NOT r.is_primary)
UNION
SELECT reference_id FROM knowledge.identity_candidate
WHERE method IN ('official_organization_registration', 'exact_regional_council', 'exact_legal_unit_siren')
  AND rule_version = 1 AND state <> 'superseded';

DROP TRIGGER recheck_withdrawal ON ingestion.withdrawal;
DROP TRIGGER recheck_biography_attachment ON ingestion.withdrawal;
DROP FUNCTION knowledge.after_withdrawal();
DROP FUNCTION knowledge.recheck_biography_attachment();
DROP FUNCTION knowledge.recheck_withdrawal(ingestion.withdrawal,boolean);
DROP FUNCTION knowledge.refresh_legal_units(uuid[],uuid,text,text);
DROP FUNCTION knowledge.refresh_organization_registrations(text);
