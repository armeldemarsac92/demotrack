INSERT INTO ingestion.source (key) VALUES ('hatvp-parliament-proofs') ON CONFLICT DO NOTHING;

CREATE TABLE ingestion.hatvp_parliament_index (
    source text PRIMARY KEY CHECK (source = 'hatvp-parliament-proofs'),
    document_id bigint NOT NULL,
    observed_at timestamptz NOT NULL,
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
);

CREATE TABLE ingestion.hatvp_parliament_reference (
    id text PRIMARY KEY CHECK (id ~ '^hatvp:parliament-reference:[0-9a-f]{64}$'),
    actor_key text NOT NULL CHECK (actor_key ~ '^(assemblee:person:PA[0-9]{1,6}|senat:person:[0-9]{5}[A-Z])$'),
    dossier_url text NOT NULL CHECK (starts_with(dossier_url, 'https://www.hatvp.fr/pages_nominatives/')),
    xml_filename text NOT NULL CHECK (right(xml_filename, 4) = '.xml'),
    last_index_id bigint NOT NULL REFERENCES ingestion.document (id),
    active_since timestamptz NOT NULL,
    check_revision bigint NOT NULL DEFAULT 0,
    checked_at timestamptz,
    next_check_at timestamptz,
    outcome text CHECK (outcome IN ('checked', 'missing', 'invalid', 'transient', 'withdrawn')),
    xml_document_id bigint,
    proved_at timestamptz,
    valid_until timestamptz,
    CHECK ((xml_document_id IS NULL) = (proved_at IS NULL) AND (proved_at IS NULL) = (valid_until IS NULL))
);

CREATE TABLE ingestion.hatvp_parliament_index_entry (
    index_id bigint NOT NULL REFERENCES ingestion.document (id),
    reference_id text NOT NULL REFERENCES ingestion.hatvp_parliament_reference (id),
    locator text NOT NULL CHECK (locator ~ '^csv:row:[0-9]+$'),
    PRIMARY KEY (index_id, reference_id)
);

CREATE TABLE ingestion.hatvp_parliament_xml_proof (
    reference_id text NOT NULL REFERENCES ingestion.hatvp_parliament_reference (id),
    document_id bigint NOT NULL REFERENCES ingestion.document (id),
    declaration_id text NOT NULL CHECK (declaration_id ~ '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'),
    declaration_version text NOT NULL CHECK (declaration_version ~ '^[A-Za-z0-9._-]{1,32}$'),
    PRIMARY KEY (reference_id, document_id)
);

CREATE INDEX hatvp_parliament_xml_tuple_idx
    ON ingestion.hatvp_parliament_xml_proof (declaration_id, declaration_version);

ALTER TABLE ingestion.hatvp_parliament_reference ADD FOREIGN KEY (id, xml_document_id)
    REFERENCES ingestion.hatvp_parliament_xml_proof (reference_id, document_id);

CREATE VIEW ingestion.active_hatvp_parliament_reference AS
SELECT reference.*, entry.locator AS index_locator, catalogue.observed_at AS index_observed_at,
       index_document.external_id AS index_document_key, index_document.sha256 AS index_sha256,
       index_document.url AS index_url
FROM ingestion.hatvp_parliament_index AS catalogue
JOIN ingestion.document AS index_document ON index_document.id = catalogue.document_id
JOIN ingestion.hatvp_parliament_index_entry AS entry ON entry.index_id = catalogue.document_id
JOIN ingestion.hatvp_parliament_reference AS reference ON reference.id = entry.reference_id
    AND reference.last_index_id = entry.index_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source IN ('hatvp-parliament-proofs', 'hatvp')
      AND ((withdrawal.scope = 'document' AND withdrawal.external_id = index_document.external_id)
        OR (withdrawal.scope = 'observation' AND withdrawal.external_id IN (
            reference.id, reference.actor_key, 'canonical:person:' || reference.actor_key)))
);

CREATE VIEW ingestion.active_hatvp_parliament_xml_proof AS
SELECT reference.*, xml.declaration_id, xml.declaration_version,
       document.external_id AS xml_document_key, document.sha256 AS xml_sha256, document.url AS xml_url
FROM ingestion.active_hatvp_parliament_reference AS reference
JOIN ingestion.hatvp_parliament_xml_proof AS xml
    ON (xml.reference_id, xml.document_id) = (reference.id, reference.xml_document_id)
JOIN ingestion.document AS document ON document.id = xml.document_id
    AND document.source = 'hatvp-parliament-proofs'
WHERE reference.proved_at >= reference.active_since
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal
      WHERE withdrawal.source IN ('hatvp-parliament-proofs', 'hatvp') AND withdrawal.scope = 'document'
        AND withdrawal.external_id IN (document.external_id,
            'hatvp:parliament-references:' || reference.xml_filename || ':' || document.sha256,
            xml.declaration_id, 'hatvp:parliament-tuple:' || xml.declaration_id || ':' || xml.declaration_version)
  );

CREATE VIEW read_model.hatvp_parliament_actor_proof AS
SELECT actor.entity_id, actor.source_entity_id AS actor_key, actor.source, actor.display_name, actor.normalized_name,
       proof.id AS observation_id, proof.locator, document.id AS document_id, document.sha256, document.url
FROM (VALUES
    ('assemblee', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip'),
    ('assemblee-archives', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'),
    ('senat', 'https://data.senat.fr/data/senateurs/export_sens.zip')
) AS provider(source, url)
JOIN ingestion.source AS active ON active.key = provider.source
JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (active.key, active.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    AND batch.publication_scope = ''
JOIN ingestion.document AS document ON document.id = batch.document_id AND document.url = provider.url
JOIN knowledge.identity AS registered ON registered.source = provider.source AND registered.kind = 'person'
JOIN read_model.projected_identity AS actor ON actor.entity_id = registered.id
    AND (actor.source, actor.source_entity_id, actor.revision, actor.document_id)
        = (provider.source, registered.source_entity_id, batch.revision, batch.document_id)
CROSS JOIN LATERAL (
    SELECT proof.id, proof.locator, proof.source_record_id FROM ingestion.public_observation AS proof
    WHERE proof.id = actor.observation_id AND proof.batch_id = batch.id AND proof.assertion_kind = 'official_record' LIMIT 1
) AS proof
WHERE CASE provider.source WHEN 'senat' THEN
        actor.source_entity_id ~ '^senat:person:[0-9]{5}[A-Z]$'
        AND proof.source_record_id = actor.source_entity_id
        AND proof.locator ~ '^export_sens\.sql#L[0-9]+ \(sen:[0-9]{5}[A-Z]\)$'
        AND right(proof.locator, 12) = '(sen:' || right(actor.source_entity_id, 6) || ')'
    ELSE
        proof.source_record_id ~ '^PA[0-9]{1,6}$' AND actor.source_entity_id = 'assemblee:person:' || proof.source_record_id
        AND proof.locator = 'json/acteur/' || proof.source_record_id || '.json#$.acteur.etatCivil.ident'
    END
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal
      WHERE withdrawal.source = ANY(CASE provider.source WHEN 'senat' THEN ARRAY['senat', 'senat-votes']
          ELSE ARRAY['assemblee', 'assemblee-archives', 'assemblee-votes'] END)
        AND withdrawal.scope = 'observation'
        AND withdrawal.external_id IN (actor.source_entity_id, split_part(actor.source_entity_id, ':', 3),
            'canonical:person:' || actor.source_entity_id)
  );

CREATE VIEW read_model.hatvp_parliament_identity_proof AS
SELECT actor.entity_id AS canonical_id, declarant.entity_id AS alias_id, actor.actor_key,
       actor.observation_id AS canonical_observation_id, actor.locator AS canonical_locator,
       actor.document_id AS canonical_document_id, actor.sha256 AS canonical_sha256, actor.url AS canonical_url,
       declarant.observation_id AS alias_observation_id, person.locator AS alias_locator,
       filing.id AS declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export.id AS export_document_id, export.sha256 AS export_sha256, export.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM ingestion.active_hatvp_parliament_xml_proof AS xml
JOIN ingestion.source AS active ON active.key = 'hatvp'
JOIN knowledge.source_projection AS projection ON (projection.source, projection.revision) = (active.key, active.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    AND batch.publication_scope = ''
JOIN ingestion.document AS export ON export.id = batch.document_id
    AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
-- The declaration table admits only one exact UUID/version per export edition.
JOIN ingestion.declaration_observation AS declaration ON (declaration.batch_id, declaration.provider_id, declaration.provider_version)
    = (batch.id, xml.declaration_id, xml.declaration_version) AND declaration.declaration_kind IN ('DI', 'DIA')
JOIN knowledge.declaration AS mapped ON mapped.observation_id = declaration.observation_id
JOIN read_model.projected_identity AS declarant ON declarant.entity_id = mapped.person_id AND declarant.kind = 'person'
    AND (declarant.source, declarant.revision, declarant.document_id) = (batch.source, batch.revision, batch.document_id)
    AND declarant.source_entity_id = declaration.person_key AND starts_with(declarant.source_entity_id, 'hatvp:person:')
CROSS JOIN LATERAL (
    SELECT id, locator, external_id FROM ingestion.public_observation
    WHERE id = declaration.observation_id AND assertion_kind = 'declaration'
      AND starts_with(external_id, 'hatvp:declaration:') LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = declarant.observation_id AND batch_id = batch.id AND assertion_kind = 'declaration'
      AND source_record_id = filing.external_id AND locator = filing.locator || '/general/declarant' LIMIT 1
) AS person
JOIN read_model.hatvp_parliament_actor_proof AS actor ON actor.actor_key = xml.actor_key
WHERE xml.valid_until > statement_timestamp()
  -- The name can veto a contradictory exact document chain. It supplies no link on its own.
  AND declarant.normalized_name <> '' AND declarant.normalized_name = actor.normalized_name
  AND (actor.source <> 'assemblee-archives' OR (
      NOT EXISTS (
          SELECT FROM read_model.hatvp_parliament_actor_proof AS current_actor
          WHERE current_actor.actor_key = actor.actor_key AND current_actor.source = 'assemblee'
      ) AND NOT EXISTS (
          SELECT FROM ingestion.source AS accepted WHERE accepted.key = 'assemblee' AND accepted.revision > 0
            AND NOT EXISTS (SELECT FROM knowledge.source_projection AS published
                WHERE (published.source, published.revision) = (accepted.key, accepted.revision))
      )
  ))
  AND NOT EXISTS (
      SELECT FROM ingestion.active_hatvp_parliament_xml_proof AS competing
      WHERE (competing.declaration_id, competing.declaration_version) = (xml.declaration_id, xml.declaration_version)
        AND (competing.actor_key, competing.dossier_url) <> (xml.actor_key, xml.dossier_url)
  );

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link AS nominal
UNION ALL
SELECT link.canonical_id, link.alias_id, NULL::bigint, NULL::bigint, NULL::text, 1,
       'exact_provider_id', link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id
FROM knowledge.assemblee_identity_link AS link
JOIN LATERAL (
    SELECT source_record_id FROM ingestion.public_observation WHERE id = link.canonical_observation_id LIMIT 1
) AS current_proof ON true
JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = link.alias_observation_id LIMIT 1
) AS archive_proof ON true
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
       NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
       proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
FROM read_model.hatvp_parliament_identity_proof AS proof
ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id);
