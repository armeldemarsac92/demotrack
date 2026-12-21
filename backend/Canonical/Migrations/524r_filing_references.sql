-- The issuer of a dossier is independent of the register that cites it.
-- The URL and the locator already belong to this same person observation.
ALTER TABLE ingestion.person_registration ADD COLUMN profile_authority text
    CHECK (profile_authority IS NULL OR (btrim(profile_authority) <> '' AND profile_locator IS NOT NULL));

-- Recover the scope only for the documented native field of the two known
-- editions. Do not infer the issuer of an unknown reference from its URL.
UPDATE ingestion.person_registration r
SET profile_authority = 'hatvp'
FROM ingestion.person_observation p
JOIN ingestion.observation o ON o.id = p.observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
JOIN ingestion.document doc ON doc.id = b.document_id
WHERE r.observation_id = p.observation_id AND p.profile_url IS NOT NULL
  AND b.publication_scope = '' AND o.assertion_kind = 'official_record'
  AND r.authority = 'assemblee' AND r.identifier = o.source_record_id
  AND r.record_locator = 'json/acteur/' || r.identifier || '.json#$.acteur.etatCivil.ident'
  AND r.profile_locator = 'json/acteur/' || r.identifier || '.json#$.acteur.uri_hatvp'
  AND ((b.source = 'assemblee' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip')
    OR (b.source = 'assemblee-archives' AND doc.url = 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'));
