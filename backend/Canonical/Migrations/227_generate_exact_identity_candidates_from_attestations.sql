CREATE TABLE knowledge.exact_identity_adapter (
    method text NOT NULL,
    rule_version integer NOT NULL CHECK (rule_version > 0),
    source text NOT NULL,
    is_anchor boolean NOT NULL,
    scope_is_reference boolean NOT NULL DEFAULT false,
    proof_view regclass NOT NULL,
    scoped_proof_lookup regproc,
    recheck_catalogue_on_withdrawal boolean NOT NULL DEFAULT false,
    PRIMARY KEY (method, rule_version, source)
);

-- Each adapter attests one exact identifier per identity. The method
-- specifies the identifier family and which evidence supplies an anchor.
CREATE VIEW knowledge.assemblee_actor_identifier_proof AS
SELECT source, source_entity_id AS reference_id, entity_id, observation_id
FROM read_model.assemblee_provider_identity_proof;

CREATE VIEW knowledge.directory_siren_identity_proof AS
SELECT canonical.source, unit.siren AS reference_id, canonical.id AS entity_id, unit.observation_id
FROM read_model.legal_unit AS unit
JOIN knowledge.identity AS canonical ON canonical.id = unit.entity_id
    AND (canonical.source, canonical.kind, canonical.source_entity_id) =
        ('entreprises', 'organization', 'entreprises:siren:' || unit.siren)
JOIN ingestion.organization_observation AS registry ON registry.observation_id = unit.observation_id
    AND registry.source_entity_id = canonical.source_entity_id AND registry.organization_kind = 'legal_unit'
    AND registry.invalid_siret IS NOT TRUE AND registry.registry_identifiers = ARRAY['siren:' || unit.siren]
JOIN ingestion.batch AS registry_batch ON registry_batch.id = registry.batch_id
    AND (registry_batch.source, registry_batch.revision, registry_batch.publication_scope) =
        (canonical.source, unit.revision, unit.siren)
JOIN read_model.projected_identity AS registry_projection ON registry_projection.entity_id = canonical.id
    AND (registry_projection.observation_id, registry_projection.kind, registry_projection.source_entity_id) =
        (registry.observation_id, canonical.kind, canonical.source_entity_id)
    AND (registry_projection.source, registry_projection.revision, registry_projection.document_id) =
        (registry_batch.source, registry_batch.revision, registry_batch.document_id)
JOIN ingestion.observation AS official
    ON (official.id, official.batch_id, official.kind) = (registry.observation_id, registry.batch_id, registry.kind)
    AND official.assertion_kind = 'official_record' AND official.locator = '$.results[0]'
    AND official.external_id = canonical.source_entity_id AND official.source_record_id = canonical.source_entity_id
WHERE unit.document_url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || unit.siren;

CREATE VIEW knowledge.lobbying_siren_identity_proof AS
SELECT registrant.source, identifier.siren AS reference_id, registrant.id AS entity_id, declaration.observation_id
FROM knowledge.identity AS registrant
CROSS JOIN LATERAL (VALUES (split_part(registrant.source_entity_id, ':', 4))) AS identifier(siren)
JOIN read_model.projected_identity AS lobbying_projection ON lobbying_projection.entity_id = registrant.id
    AND (lobbying_projection.source, lobbying_projection.kind, lobbying_projection.source_entity_id) =
        (registrant.source, registrant.kind, registrant.source_entity_id)
JOIN ingestion.organization_observation AS declaration ON declaration.observation_id = lobbying_projection.observation_id
    AND declaration.source_entity_id = registrant.source_entity_id
    AND declaration.organization_kind = 'registered_interest_organization'
    AND declaration.invalid_siret IS NOT TRUE AND declaration.registry_identifiers = ARRAY['siren:' || identifier.siren]
JOIN ingestion.batch AS export ON export.id = declaration.batch_id
    AND (export.source, export.revision, export.document_id) =
        (lobbying_projection.source, lobbying_projection.revision, lobbying_projection.document_id)
    AND export.publication_scope = '' AND export.publication_mode = 'snapshot'
JOIN ingestion.document AS directory ON (directory.source, directory.id) = (export.source, export.document_id)
    AND directory.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation AS proof
    WHERE (proof.id, proof.batch_id, proof.kind) = (declaration.observation_id, declaration.batch_id, declaration.kind)
      AND proof.assertion_kind = 'declaration' AND proof.locator ~ '^\$\.publications\[[0-9]+\]$'
      AND proof.external_id = registrant.source_entity_id AND proof.source_record_id = registrant.source_entity_id
    LIMIT 1
) AS declared
WHERE registrant.source = 'lobbying' AND registrant.kind = 'organization'
  AND identifier.siren ~ '^[0-9]{9}$' AND registrant.source_entity_id = 'lobbying:org:SIREN:' || identifier.siren
  AND read_model.source_edition_is_current(export.source, export.revision);

CREATE OR REPLACE VIEW read_model.lobbying_legal_unit_proof AS
SELECT unit.entity_id AS canonical_id, registrant.entity_id AS alias_id,
       unit.observation_id AS canonical_observation_id, registrant.observation_id AS alias_observation_id,
       unit.reference_id AS siren
FROM knowledge.directory_siren_identity_proof AS unit
JOIN knowledge.lobbying_siren_identity_proof AS registrant USING (reference_id);

CREATE FUNCTION knowledge.assemblee_actor_identifier_lookup(source_key text, identifiers text[])
RETURNS SETOF knowledge.assemblee_actor_identifier_proof LANGUAGE sql STABLE AS $$
    SELECT proof.*
    FROM (SELECT DISTINCT unnest(identifiers) AS reference_id) AS requested
    JOIN knowledge.identity AS expected
        ON (expected.source, expected.kind, expected.source_entity_id) = (source_key, 'person', requested.reference_id)
    JOIN knowledge.assemblee_actor_identifier_proof AS proof
        ON (proof.entity_id, proof.reference_id) = (expected.id, requested.reference_id);
$$;

CREATE FUNCTION knowledge.directory_siren_identity_lookup(source_key text, identifiers text[])
RETURNS SETOF knowledge.directory_siren_identity_proof LANGUAGE sql STABLE AS $$
    SELECT proof.*
    FROM (SELECT DISTINCT unnest(identifiers) AS reference_id) AS requested
    JOIN knowledge.identity AS expected ON (expected.source, expected.kind, expected.source_entity_id)
        = (source_key, 'organization', 'entreprises:siren:' || requested.reference_id)
    JOIN knowledge.directory_siren_identity_proof AS proof
        ON (proof.entity_id, proof.reference_id) = (expected.id, requested.reference_id);
$$;

CREATE FUNCTION knowledge.lobbying_siren_identity_lookup(source_key text, identifiers text[])
RETURNS SETOF knowledge.lobbying_siren_identity_proof LANGUAGE sql STABLE AS $$
    SELECT proof.*
    FROM (SELECT DISTINCT unnest(identifiers) AS reference_id) AS requested
    JOIN knowledge.identity AS expected ON (expected.source, expected.kind, expected.source_entity_id)
        = (source_key, 'organization', 'lobbying:org:SIREN:' || requested.reference_id)
    JOIN knowledge.lobbying_siren_identity_proof AS proof
        ON (proof.entity_id, proof.reference_id) = (expected.id, requested.reference_id);
$$;

INSERT INTO knowledge.exact_identity_adapter (method, rule_version, source, is_anchor, scope_is_reference, proof_view,
                                              scoped_proof_lookup, recheck_catalogue_on_withdrawal)
VALUES ('exact_provider_id', 1, 'assemblee', true, false, 'knowledge.assemblee_actor_identifier_proof',
        'knowledge.assemblee_actor_identifier_lookup', false),
       ('exact_provider_id', 1, 'assemblee-archives', false, false, 'knowledge.assemblee_actor_identifier_proof',
        'knowledge.assemblee_actor_identifier_lookup', false),
       ('exact_legal_unit_siren', 1, 'entreprises', true, true, 'knowledge.directory_siren_identity_proof',
        'knowledge.directory_siren_identity_lookup', true),
       ('exact_legal_unit_siren', 1, 'lobbying', false, false, 'knowledge.lobbying_siren_identity_proof',
        'knowledge.lobbying_siren_identity_lookup', true);

CREATE FUNCTION knowledge.exact_identity_candidates(method_key text, version integer, identifiers text[])
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint, reference_id text)
LANGUAGE plpgsql STABLE AS $$
DECLARE
    adapter record;
BEGIN
    FOR adapter IN
        SELECT CASE WHEN identifiers IS NOT NULL AND anchor.scoped_proof_lookup IS NOT NULL
                    THEN format('%s($2, $1)', anchor.scoped_proof_lookup) ELSE anchor.proof_view::text END AS anchor_input,
               CASE WHEN identifiers IS NOT NULL AND alias.scoped_proof_lookup IS NOT NULL
                    THEN format('%s($3, $1)', alias.scoped_proof_lookup) ELSE alias.proof_view::text END AS alias_input,
               anchor.source AS anchor_source, alias.source AS alias_source
        FROM knowledge.exact_identity_adapter AS anchor
        JOIN knowledge.exact_identity_adapter AS alias USING (method, rule_version)
        WHERE (anchor.method, anchor.rule_version) = (method_key, version) AND anchor.is_anchor AND NOT alias.is_anchor
    LOOP
        RETURN QUERY EXECUTE format($pair$
            SELECT anchor.entity_id, alias.entity_id, anchor.observation_id, alias.observation_id, anchor.reference_id
            FROM %s AS anchor JOIN %s AS alias USING (reference_id)
            WHERE anchor.source = $2 AND alias.source = $3
              AND ($1 IS NULL OR anchor.reference_id = ANY($1))
            $pair$, adapter.anchor_input, adapter.alias_input)
        USING identifiers, adapter.anchor_source, adapter.alias_source;
    END LOOP;
END;
$$;

-- An accepted edition can hide unrelated current proofs before its projection.
-- Limit a withdrawal to the requested document, observation or successor key.
CREATE FUNCTION knowledge.exact_identity_withdrawal_references(method_key text, requested_version integer, changed_source text,
                                                                 withdrawal_scope text, withdrawal_key text)
RETURNS TABLE (reference_id text) LANGUAGE sql STABLE AS $$
    WITH successor_keys AS MATERIALIZED (
        SELECT alias.scope, alias.external_id
        FROM ingestion.batch AS batch
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id
        WHERE withdrawal_scope = 'observation' AND batch.source = changed_source
          AND observation.external_id = withdrawal_key AND alias.carry_forward
    ), withdrawal_keys AS (
        SELECT withdrawal_scope AS scope, withdrawal_key AS external_id
        UNION SELECT scope, external_id FROM successor_keys
    )
    SELECT DISTINCT candidate.reference_id
    FROM knowledge.identity_candidate AS candidate
    JOIN knowledge.exact_identity_adapter AS adapter ON (adapter.method, adapter.rule_version, adapter.source)
        = (candidate.method, candidate.rule_version, changed_source)
    JOIN ingestion.observation AS proof ON proof.id = CASE WHEN adapter.is_anchor
        THEN candidate.claim_observation_id ELSE candidate.decision_observation_id END
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = changed_source
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE (candidate.method, candidate.rule_version) = (method_key, requested_version) AND candidate.state <> 'superseded'
      AND (
          EXISTS (
              SELECT FROM withdrawal_keys AS key
              WHERE (key.scope = 'observation' AND key.external_id IN (proof.external_id, proof.source_record_id))
                 OR (key.scope = 'document' AND key.external_id = ANY(ingestion.document_withdrawal_keys(
                     document.source, document.external_id, document.version, document.sha256)))
                 OR EXISTS (
                     SELECT FROM ingestion.observation_withdrawal_key AS alias WHERE alias.observation_id = proof.id
                       AND (alias.scope, alias.external_id) = (key.scope, key.external_id)
                 )
          )
          OR EXISTS (
              SELECT FROM ingestion.observation_exclusion_group AS guarded
              JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
                  AND withdrawn.group_key = guarded.group_key
              JOIN ingestion.observation_exclusion_group AS requested ON requested.group_key = guarded.group_key
              JOIN ingestion.observation AS target ON target.id = requested.observation_id AND target.batch_id = proof.batch_id
              WHERE withdrawal_scope = 'observation' AND target.external_id = withdrawal_key
                AND guarded.observation_id = proof.id
                AND NOT (coalesce(guarded.member_key, proof.external_id) = ANY(withdrawn.retained_keys))
          )
      );
$$;
