-- A mention identifies a participant through one position. An absent
-- relationship must never make that person look independently documented.
CREATE TABLE ingestion.person_mention (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.person_observation ON DELETE CASCADE,
    position_key text CHECK (btrim(position_key) <> '')
);

CREATE TABLE ingestion.organization_registration (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    authority text NOT NULL CHECK (btrim(authority) <> ''),
    identifier text NOT NULL CHECK (btrim(identifier) <> ''),
    is_primary boolean NOT NULL
);
CREATE INDEX organization_registration_number ON ingestion.organization_registration (authority, identifier);

-- Recover the explicit dependency for old mandates before changing the reads.
-- An ambiguous locator is retained without an actionable key.
INSERT INTO ingestion.person_mention (observation_id, position_key)
SELECT person.observation_id, CASE WHEN count(role.id) = 1 THEN min(role.external_id) END
FROM ingestion.person_observation person
JOIN ingestion.batch b ON b.id = person.batch_id
LEFT JOIN ingestion.position_observation position ON (position.batch_id, position.person_key) =
    (person.batch_id, person.source_entity_id) AND position.position_kind = 'parliamentary_collaboration'
LEFT JOIN ingestion.observation role ON role.id = position.observation_id
WHERE b.source = 'assemblee' AND starts_with(person.source_entity_id, 'assemblee:collaboration-person:')
GROUP BY person.observation_id;

-- Both editions of the original official directory use the issuing body's
-- local number. Keep the register distinct from a publisher's technical key.
INSERT INTO ingestion.organization_registration (observation_id, authority, identifier, is_primary)
SELECT org.observation_id, 'assemblee', proof.source_record_id, b.source = 'assemblee'
FROM ingestion.organization_observation org
JOIN ingestion.batch b ON b.id = org.batch_id
JOIN ingestion.document doc ON doc.id = b.document_id
JOIN ingestion.observation proof ON proof.id = org.observation_id
WHERE b.publication_scope = '' AND proof.assertion_kind = 'official_record'
  AND proof.source_record_id ~ '^PO[0-9]+$'
  AND org.source_entity_id = 'assemblee:org:' || proof.source_record_id
  AND proof.locator = 'json/organe/' || proof.source_record_id || '.json#$.organe'
  AND ((b.source = 'assemblee' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip')
    OR (b.source = 'assemblee-archives' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'));

ANALYZE ingestion.person_mention;
ANALYZE ingestion.organization_registration;

CREATE VIEW read_model.registered_organization_entry AS
SELECT actor.entity_id, credential.authority, credential.identifier, credential.is_primary,
       document.sha256 AS document_sha256, detail.organization_kind
FROM ingestion.organization_registration credential
JOIN ingestion.organization_observation detail USING (observation_id)
JOIN ingestion.batch batch ON batch.id = detail.batch_id AND batch.publication_scope = ''
JOIN knowledge.source_projection current USING (source, revision)
JOIN read_model.projected_identity actor ON actor.observation_id = credential.observation_id
    AND (actor.source, actor.revision, actor.document_id, actor.kind) = (batch.source, batch.revision, batch.document_id, 'organization')
LEFT JOIN ingestion.observation_document original ON original.observation_id = credential.observation_id
JOIN ingestion.document document ON document.id = coalesce(original.document_id, batch.document_id)
CROSS JOIN LATERAL (
    SELECT FROM read_model.published_identity p WHERE p.entity_id = actor.entity_id
        AND p.observation_id = credential.observation_id LIMIT 1
) visible
WHERE EXISTS (SELECT FROM ingestion.public_observation WHERE id = credential.observation_id
              AND batch_id = batch.id AND assertion_kind = 'official_record' OFFSET 0)
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id);
