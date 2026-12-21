-- Register identifiers and filing authorship are properties of the individual
-- observations. The mapping below is a one-time import of pre-typed editions.
CREATE TABLE ingestion.person_registration (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.person_observation ON DELETE CASCADE,
    authority text NOT NULL CHECK (btrim(authority) <> '' AND strpos(authority, ':') = 0),
    identifier text NOT NULL CHECK (btrim(identifier) <> ''),
    is_primary boolean NOT NULL,
    record_locator text CHECK (btrim(record_locator) <> ''),
    profile_locator text CHECK (btrim(profile_locator) <> ''),
    reference_id text GENERATED ALWAYS AS (authority || ':person:' || identifier) STORED
);
CREATE INDEX person_registration_key ON ingestion.person_registration (reference_id, is_primary);
CREATE INDEX person_registration_authority ON ingestion.person_registration (authority, identifier);

-- Retain every identifier that satisfied the original contract, including
-- authorities introduced by configuration. The role was implicit before K01.
INSERT INTO ingestion.person_registration (observation_id, authority, identifier, is_primary)
SELECT p.observation_id, p.identifier_authority, o.source_record_id, b.source = p.identifier_authority
FROM ingestion.person_observation p
JOIN ingestion.observation o ON o.id = p.observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
WHERE b.publication_scope = '' AND p.identifier_authority IS NOT NULL
  AND o.assertion_kind = 'official_record'
  AND p.source_entity_id = p.identifier_authority || ':person:' || o.source_record_id;

-- Authorship additionally requires a verified locator in the register. Only
-- recover it from an edition whose origin and row were fully checked.
UPDATE ingestion.person_registration credential
SET record_locator = o.locator,
    profile_locator = CASE WHEN p.profile_url IS NOT NULL THEN replace(o.locator, '.etatCivil.ident', '.uri_hatvp') END
FROM ingestion.person_observation p
JOIN ingestion.observation o ON o.id = p.observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
JOIN ingestion.document doc ON doc.id = b.document_id
WHERE credential.observation_id = p.observation_id AND credential.authority = 'assemblee'
  AND ((b.source = 'assemblee' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip')
    OR (b.source = 'assemblee-archives' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'))
  AND o.source_record_id ~ '^PA[0-9]+$'
  AND o.locator = 'json/acteur/' || o.source_record_id || '.json#$.acteur.etatCivil.ident';

-- These editions predate the use of a common person identifier by both chambers.
INSERT INTO ingestion.person_registration (observation_id, authority, identifier, is_primary, record_locator)
SELECT p.observation_id, 'senat', right(p.source_entity_id, 6), true, o.locator
FROM ingestion.person_observation p
JOIN ingestion.observation o ON o.id = p.observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
JOIN ingestion.document doc ON doc.id = b.document_id
WHERE b.source = 'senat' AND b.publication_scope = ''
  AND doc.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
  AND p.source_entity_id ~ '^senat:person:[A-Za-z0-9]{6}$'
  AND o.source_record_id = p.source_entity_id AND o.assertion_kind = 'official_record'
  AND o.locator ~ '^export_sens\.sql#L[0-9]+ \(sen:[A-Za-z0-9]{6}\)$'
  AND right(o.locator, 12) = '(sen:' || right(p.source_entity_id, 6) || ')'
ON CONFLICT (observation_id) DO UPDATE SET record_locator = EXCLUDED.record_locator;

ALTER TABLE ingestion.declaration_observation ADD COLUMN filing_authority text
    CHECK (btrim(filing_authority) <> '');
CREATE INDEX registered_filing ON ingestion.declaration_observation (filing_authority, provider_id, provider_version)
    WHERE filing_authority IS NOT NULL;

UPDATE ingestion.declaration_observation filing SET filing_authority = 'hatvp'
FROM ingestion.batch b
JOIN ingestion.document doc ON doc.id = b.document_id
JOIN ingestion.observation record ON record.batch_id = b.id AND record.assertion_kind = 'declaration'
JOIN ingestion.person_observation author ON author.batch_id = b.id
JOIN ingestion.observation evidence ON evidence.id = author.observation_id
    AND evidence.source_record_id = record.external_id AND evidence.assertion_kind = 'declaration'
    AND evidence.locator = record.locator || '/general/declarant'
WHERE b.source = 'hatvp' AND b.publication_scope = ''
  AND doc.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
  AND filing.observation_id = record.id AND filing.batch_id = b.id
  AND filing.person_key = author.source_entity_id AND starts_with(author.source_entity_id, 'hatvp:person:')
  AND filing.declaration_kind IN ('DI','DIA') AND starts_with(record.external_id, 'hatvp:declaration:');

ANALYZE ingestion.person_registration;
ANALYZE ingestion.declaration_observation;
