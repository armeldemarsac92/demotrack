-- These read models expose facts and their current permissions. Neither the
-- roster nor the directory chooses an identity for the declarant.
CREATE VIEW ingestion.public_filing_entry AS
SELECT entry.*, c.observed_at, checked.active_since, checked.document_id, checked.proved_at, checked.valid_until
FROM ingestion.filing_entry entry
JOIN ingestion.filing_catalogue c ON c.document_id = entry.index_document_id
LEFT JOIN ingestion.filing_check checked USING (reference_id, index_document_id)
WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document d WHERE d.id = entry.index_document_id)
  AND NOT EXISTS (SELECT FROM ingestion.restricted_filing_piece r
                  WHERE (r.document_id, r.reference_id) = (entry.index_document_id, entry.reference_id));

CREATE VIEW ingestion.public_filing_document AS
SELECT entry.*, proof.filing_id, proof.version, proof.identifier_locator, proof.version_locator
FROM ingestion.public_filing_entry entry
JOIN ingestion.filing_document proof USING (reference_id, document_id)
WHERE entry.proved_at >= entry.active_since AND entry.valid_until > statement_timestamp()
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document d WHERE d.id = proof.document_id)
  AND NOT EXISTS (SELECT FROM ingestion.restricted_filing_piece r
                  WHERE (r.document_id, r.reference_id) = (proof.document_id, proof.reference_id));

-- An index entry without an individual statement still counts when it
-- independently names a different owner for a dossier.
CREATE VIEW knowledge.filing_dossier AS
WITH directory AS MATERIALIZED (
    SELECT filing_authority, dossier_url, person_authority, person_identifier FROM ingestion.public_filing_entry
), multiple_dossiers AS (
    SELECT filing_authority, person_authority, person_identifier FROM directory
    GROUP BY filing_authority, person_authority, person_identifier HAVING count(DISTINCT dossier_url) > 1
)
SELECT proof.filing_authority, proof.filing_id, proof.version,
       CASE WHEN count(DISTINCT (entry.person_authority, entry.person_identifier, entry.dossier_url)) = 1
                 AND count(conflict.person_identifier) = 0 THEN min(proof.dossier_url) END AS dossier_url
FROM ingestion.public_filing_document proof
JOIN directory entry USING (filing_authority, dossier_url)
LEFT JOIN multiple_dossiers conflict ON
    (conflict.filing_authority, conflict.person_authority, conflict.person_identifier) =
    (entry.filing_authority, entry.person_authority, entry.person_identifier)
GROUP BY proof.filing_authority, proof.filing_id, proof.version;

CREATE VIEW knowledge.filing_author AS
SELECT statement.filing_authority, statement.provider_id AS filing_id, statement.provider_version AS version,
       statement.observation_id AS declaration_observation_id, proof.locator AS declaration_locator,
       author.entity_id, author.observation_id, author.display_name, person.locator, b.document_id
FROM ingestion.declaration_observation statement
JOIN ingestion.batch b ON b.id = statement.batch_id AND b.publication_scope = ''
JOIN knowledge.source_projection current USING (source, revision)
JOIN knowledge.declaration mapped ON mapped.observation_id = statement.observation_id
JOIN read_model.projected_identity author ON (author.entity_id, author.source_entity_id, author.kind, author.document_id)
    = (mapped.person_id, statement.person_key, 'person', b.document_id)
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = statement.observation_id AND batch_id = b.id AND assertion_kind = 'declaration' LIMIT 1
) proof
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = author.observation_id AND batch_id = b.id AND assertion_kind = 'declaration' LIMIT 1
) person
WHERE statement.filing_authority IS NOT NULL
  AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = b.source
                  AND newer.publication_scope = '' AND newer.revision > b.revision)
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = b.document_id);

-- Incumbents and archived registrations are distinct witnesses. A primary
-- edition awaiting projection suspends use of an archive for that authority.
CREATE VIEW knowledge.filing_registration AS
SELECT registered.*, person.display_name, person.document_id, proof.locator, actor.profile_url,
       EXISTS (
           SELECT FROM (
               SELECT observation_id, organization_id, document_id FROM read_model.projected_position
               WHERE person_id = registered.entity_id OFFSET 0
           ) held
           JOIN ingestion.position_observation term USING (observation_id)
           JOIN read_model.projected_identity body ON body.entity_id = held.organization_id
           JOIN ingestion.organization_observation organization ON organization.observation_id = body.observation_id
           WHERE held.document_id = person.document_id AND term.position_kind = 'parliamentary_mandate'
             AND organization.organization_kind = 'parliamentary_chamber'
             AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = held.observation_id OFFSET 0)
             AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = body.observation_id OFFSET 0)
       ) AS has_mandate
FROM knowledge.registered_person registered
JOIN read_model.projected_identity person ON person.observation_id = registered.observation_id
JOIN ingestion.person_observation actor ON actor.observation_id = registered.observation_id
JOIN ingestion.observation proof ON proof.id = registered.observation_id
WHERE registered.record_locator = proof.locator
  AND NOT EXISTS (SELECT FROM ingestion.restricted_registration w WHERE w.authority = registered.authority
    AND w.external_id IN (registered.reference_id, registered.identifier, 'canonical:person:' || registered.reference_id))
  AND (registered.is_primary OR NOT EXISTS (
      SELECT FROM ingestion.person_registration credential
      JOIN ingestion.person_observation prior USING (observation_id)
      JOIN ingestion.batch batch ON batch.id = prior.batch_id AND batch.publication_scope = ''
      LEFT JOIN knowledge.source_projection current USING (source)
      WHERE credential.authority = registered.authority AND credential.is_primary
        AND EXISTS (SELECT FROM ingestion.batch incoming WHERE incoming.source = batch.source
                    AND incoming.publication_scope = '' AND incoming.revision > coalesce(current.revision, 0))));

CREATE VIEW knowledge.filing_inputs AS
SELECT actor.entity_id AS canonical_id, author.entity_id AS alias_id, actor.reference_id AS actor_key,
       actor.observation_id AS canonical_observation_id, actor.locator AS canonical_locator,
       actor.document_id AS canonical_document_id, author.observation_id AS alias_observation_id,
       author.locator AS alias_locator, author.declaration_observation_id, author.declaration_locator,
       entry.filing_id AS declaration_id, entry.version AS declaration_version, author.document_id AS export_document_id,
       entry.reference_id, entry.dossier_url, entry.index_document_id, entry.locator AS index_locator,
       entry.observed_at AS index_observed_at, entry.document_id AS statement_document_id,
       entry.identifier_locator, entry.version_locator, entry.proved_at, entry.valid_until,
       actor.is_primary, actor.has_mandate, actor.profile_url, actor.display_name AS registered_name,
       author.display_name AS declared_name, actor.authority AS register_authority, entry.filing_authority
FROM ingestion.public_filing_document entry
JOIN knowledge.filing_dossier USING (filing_authority, filing_id, version, dossier_url)
JOIN knowledge.filing_author author USING (filing_authority, filing_id, version)
CROSS JOIN LATERAL (
    SELECT * FROM knowledge.filing_registration
    WHERE (authority, identifier) = (entry.person_authority, entry.person_identifier) OFFSET 0
) actor;

-- This opaque storage key preserves the historical foreign keys, transitions
-- and API contracts. Every issuer uses the same rule.
CREATE VIEW read_model.filing_identity_method AS
SELECT 'exact_hatvp_parliament_declaration'::text AS method;

CREATE OR REPLACE VIEW knowledge.declaration_review_key AS
SELECT mapped.person_id AS alias_id
FROM ingestion.public_filing_document proof
JOIN ingestion.declaration_observation statement ON (statement.filing_authority, statement.provider_id, statement.provider_version)
    = (proof.filing_authority, proof.filing_id, proof.version)
JOIN knowledge.declaration mapped ON mapped.observation_id = statement.observation_id
UNION
SELECT subject_id FROM knowledge.identity_candidate
WHERE method = (SELECT method FROM read_model.filing_identity_method) AND rule_version = 1 AND state <> 'superseded';

CREATE OR REPLACE VIEW knowledge.declaration_review_window AS
SELECT EXISTS (SELECT FROM ingestion.filing_catalogue) OR EXISTS (SELECT FROM knowledge.filing_recheck) AS active;
