CREATE INDEX graph_edge_position_proof_idx ON read_model.graph_edge (observation_id) WHERE fact_kind = 'position';

CREATE OR REPLACE FUNCTION read_model.career_position_is_public(position_id bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    visible boolean;
BEGIN
    SELECT read_model.graph_edge_is_public(edge) INTO visible
    FROM read_model.graph_edge AS edge WHERE edge.observation_id = position_id AND edge.fact_kind = 'position'
    LIMIT 1;

    IF FOUND THEN
        RETURN visible;
    END IF;

    -- A documented position without a named organization has no graph edge.
    RETURN EXISTS (SELECT FROM read_model.position AS position WHERE position.observation_id = position_id LIMIT 1);
END;
$$;

CREATE OR REPLACE FUNCTION read_model.career_bodacc_identity(position_id bigint)
RETURNS TABLE (siren text, private_sector boolean) LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
BEGIN
    RETURN QUERY
    SELECT mandate.siren,
           2 = (SELECT count(*) FROM ingestion.bodacc_mandate_notice AS notice
                WHERE notice.batch_id = mandate.batch_id
                  AND (lower(notice.verified_facts::jsonb #>> '{verifiedFacts,legalForm}') ~ '^société d[''’]exercice libéral( |$)'
                       OR lower(notice.verified_facts::jsonb #>> '{verifiedFacts,legalForm}') ~ '^société coopérative (ouvrière|et participative) '))
    FROM read_model.bodacc_mandate AS mandate
    WHERE mandate.position_observation_id = position_id
    LIMIT 1;
END;
$$;

CREATE FUNCTION read_model.search_identity_is_current(identity_id uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.projected_identity AS identity
        JOIN ingestion.observation AS observation ON observation.id = identity.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
        WHERE identity.entity_id = identity_id AND CASE
            WHEN batch.publication_scope <> '' THEN EXISTS (
                SELECT FROM ingestion.source_scope AS accepted
                JOIN knowledge.scope_projection AS published USING (source, scope, revision)
                WHERE (accepted.source, accepted.scope, accepted.revision) = (batch.source, batch.publication_scope, batch.revision)
            )
            ELSE EXISTS (
                SELECT FROM ingestion.source AS accepted
                JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (accepted.key, accepted.revision)
                WHERE accepted.key = batch.source AND (batch.source = 'jorf' OR accepted.revision = batch.revision)
            )
        END
    );
$$;

CREATE OR REPLACE FUNCTION read_model.search_contract_organizations(
    terms text, registry_number text, after_id uuid, page_size integer)
RETURNS TABLE (organization_id uuid, observation_id bigint, label text, locator text)
LANGUAGE sql STABLE
AS $$
    SELECT identity.entity_id, party.observation_id,
           (CASE party.role WHEN 'buyer' THEN 'Acheteur' ELSE 'Titulaire' END) || ' · ' ||
               coalesce(nullif(market.subject, ''), 'Marché public'), party.locator
    FROM read_model.projected_identity AS candidate
    JOIN ingestion.organization_observation AS organization ON organization.observation_id = candidate.observation_id
    CROSS JOIN LATERAL (
        SELECT array_agg(DISTINCT substr(reference, 7)) FILTER (WHERE starts_with(reference, 'siren:')) AS sirens,
               array_agg(DISTINCT substr(reference, 7)) FILTER (WHERE starts_with(reference, 'siret:')) AS sirets
        FROM unnest(organization.registry_identifiers) AS registry(reference)
    ) AS identifiers
    CROSS JOIN LATERAL (
        SELECT CASE
            WHEN organization.organization_kind <> 'legal_unit' AND cardinality(identifiers.sirets) > 0
            THEN CASE WHEN cardinality(identifiers.sirets) = 1 THEN identifiers.sirets[1] END
            ELSE CASE WHEN cardinality(identifiers.sirens) = 1 THEN identifiers.sirens[1] END
        END AS number
    ) AS attested
    CROSS JOIN LATERAL (
        SELECT match.observation_id, match.locator, match.role
        FROM (
            SELECT match.observation_id, match.locator, match.role, match.party_ordinal
            FROM read_model.public_contract_party AS match
            WHERE length(attested.number) = 9 AND match.siren = attested.number AND match.identifier_valid
              AND (length(coalesce(registry_number, '')) <> 14 OR match.siret = registry_number)
            UNION ALL
            SELECT match.observation_id, match.locator, match.role, match.party_ordinal
            FROM read_model.public_contract_party AS match
            WHERE length(attested.number) = 14 AND match.siret = attested.number AND match.identifier_valid
        ) AS match
        ORDER BY match.observation_id DESC, match.party_ordinal
        LIMIT 1
    ) AS party
    CROSS JOIN LATERAL (
        SELECT evidence.subject
        FROM read_model.public_contract_evidence AS evidence
        WHERE evidence.observation_id = party.observation_id
        LIMIT 1
    ) AS market
    CROSS JOIN LATERAL (
        SELECT identity.entity_id
        FROM read_model.identity AS identity
        WHERE identity.entity_id = candidate.entity_id
        LIMIT 1
    ) AS identity
    WHERE candidate.kind = 'organization'
      AND (after_id IS NULL OR candidate.entity_id > after_id)
      AND organization.invalid_siret IS NOT TRUE
      AND cardinality(organization.registry_identifiers) > 0
      AND (terms IS NULL OR to_tsvector('simple', candidate.normalized_name) @@ to_tsquery('simple', terms)
           OR (registry_number IS NOT NULL AND
               (attested.number = registry_number
                    OR (length(registry_number) = 9 AND left(attested.number, 9) = registry_number)
                    OR (length(registry_number) = 14 AND attested.number = left(registry_number, 9)))))
      AND CASE
          WHEN candidate.source = 'entreprises' THEN true
          ELSE EXISTS (
              SELECT FROM ingestion.source AS active
              WHERE (active.key, active.revision) = (candidate.source, candidate.revision)
          )
      END
    ORDER BY candidate.entity_id
    LIMIT page_size;
$$;
