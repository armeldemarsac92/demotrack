-- Historical links address a declared party even when no legal identifier can be verified.
CREATE INDEX IF NOT EXISTS public_contract_party_key_idx
    ON ingestion.public_contract_party (identifier_key, batch_id, observation_id, party_ordinal);

CREATE INDEX IF NOT EXISTS projected_identity_search_name_idx
    ON read_model.projected_identity USING gin (to_tsvector('simple', normalized_name));

CREATE OR REPLACE FUNCTION read_model.search_contract_party(registry_type text, registry_number text)
RETURNS TABLE (observation_id bigint, label text, locator text)
LANGUAGE plpgsql STABLE ROWS 1 AS $function$
DECLARE
    candidate record;
BEGIN
    FOR candidate IN
        SELECT party.observation_id AS id, party.party_ordinal, party.contract_key, party.version_key
        FROM ingestion.public_contract_party AS party
        WHERE registry_type = 'siren' AND party.siren = registry_number AND party.identifier_valid
        UNION ALL
        SELECT party.observation_id AS id, party.party_ordinal, party.contract_key, party.version_key
        FROM ingestion.public_contract_party AS party
        WHERE registry_type = 'siret' AND party.siret = registry_number AND party.identifier_valid
        ORDER BY contract_key, version_key, id, party_ordinal
    LOOP
        RETURN QUERY
        SELECT party.observation_id,
               CASE party.role WHEN 'buyer' THEN 'Acheteur' ELSE 'Titulaire' END || ' · ' ||
                   coalesce(nullif(market.subject, ''), 'Marché public'), party.locator
        FROM read_model.public_contract_party AS party
        JOIN ingestion.public_contract_observation AS market USING (observation_id)
        WHERE (party.observation_id, party.party_ordinal) = (candidate.id, candidate.party_ordinal)
          AND party.siren IS NOT NULL
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.document AS document ON document.id = linked.document_id
              WHERE linked.observation_id = party.observation_id AND (document.source <> 'decp' OR EXISTS (
                  SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = linked.document_id))
          );
        EXIT WHEN FOUND;
    END LOOP;
END;
$function$;

-- A fresh schema's registration view starts with directory and HATVP clients
-- as its witnesses. The restored schema already checks DECP through migration 400.
DO $migration$
BEGIN
    IF to_regprocedure('ingestion.legal_unit_has_public_attestation(text)') IS NOT NULL THEN
        RETURN;
    END IF;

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
      AND CASE WHEN ingestion.legal_unit_has_directory_attestation(unit.siren) THEN true
               ELSE EXISTS (SELECT FROM read_model.search_contract_party('siren', unit.siren))
          END;
END
$migration$;

CREATE OR REPLACE FUNCTION read_model.search_contract_organizations(
    terms text, registry_number text, after_id uuid, page_size integer)
RETURNS TABLE (organization_id uuid, observation_id bigint, label text, locator text)
LANGUAGE plpgsql STABLE AS $function$
DECLARE
    candidate record;
    emitted integer := 0;
BEGIN
    IF page_size < 1 THEN RETURN; END IF;

    FOR candidate IN
        SELECT identity.entity_id, identity.observation_id, attested.number
        FROM read_model.projected_identity AS identity
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = identity.observation_id
        CROSS JOIN LATERAL (
            SELECT array_agg(DISTINCT substr(reference, 7)) FILTER (WHERE starts_with(reference, 'siren:')) AS sirens,
                   array_agg(DISTINCT substr(reference, 7)) FILTER (WHERE starts_with(reference, 'siret:')) AS sirets
            FROM unnest(organization.registry_identifiers) AS registry(reference)
        ) AS identifiers
        CROSS JOIN LATERAL (
            SELECT CASE
                WHEN organization.organization_kind <> 'legal_unit' AND cardinality(identifiers.sirets) > 0
                THEN CASE WHEN cardinality(identifiers.sirets) = 1 AND identifiers.sirets[1] ~ '^[0-9]{14}$'
                          THEN identifiers.sirets[1] END
                ELSE CASE WHEN cardinality(identifiers.sirens) = 1 AND ingestion.is_valid_siren(identifiers.sirens[1])
                          THEN identifiers.sirens[1] END
            END AS number
        ) AS attested
        WHERE identity.kind = 'organization' AND organization.invalid_siret IS NOT TRUE
          AND cardinality(organization.registry_identifiers) > 0 AND attested.number IS NOT NULL
          AND (after_id IS NULL OR identity.entity_id > after_id)
          AND CASE WHEN length(attested.number) = 14
                   THEN EXISTS (SELECT FROM ingestion.public_contract_party p WHERE p.siret = attested.number)
                   ELSE EXISTS (SELECT FROM ingestion.public_contract_party p WHERE p.siren = attested.number) END
          AND ((registry_number IS NULL AND (terms IS NULL
                    OR to_tsvector('simple', identity.normalized_name) @@ to_tsquery('simple', terms)))
               OR attested.number = registry_number
               OR (length(registry_number) = 9 AND left(attested.number, 9) = registry_number)
               OR (length(registry_number) = 14 AND attested.number = left(registry_number, 9)))
        ORDER BY identity.entity_id
    LOOP
        IF NOT EXISTS (
            SELECT FROM read_model.published_identity AS visible
            WHERE (visible.entity_id, visible.observation_id) = (candidate.entity_id, candidate.observation_id)
        ) THEN
            CONTINUE;
        END IF;

        -- A SIREN can identify the legal unit of a queried establishment.
        -- The market still has to publish the exact SIRET.
        RETURN QUERY
        SELECT candidate.entity_id, proof.observation_id, proof.label, proof.locator
        FROM read_model.search_contract_party(
            CASE WHEN length(candidate.number) = 14 OR length(registry_number) = 14 THEN 'siret' ELSE 'siren' END,
            CASE WHEN length(registry_number) = 14 THEN registry_number ELSE candidate.number END
        ) AS proof;
        IF FOUND THEN
            emitted := emitted + 1;
            EXIT WHEN emitted >= page_size;
        END IF;
    END LOOP;
END;
$function$;
