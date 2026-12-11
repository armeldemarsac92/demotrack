CREATE FUNCTION read_model.search_contract_party(registry_type text, registry_number text)
RETURNS TABLE (observation_id bigint, label text, locator text)
LANGUAGE plpgsql STABLE ROWS 1 AS $$
BEGIN
    RETURN QUERY
    SELECT match.observation_id,
           (CASE match.role WHEN 'buyer' THEN 'Acheteur' ELSE 'Titulaire' END) || ' · ' ||
               coalesce(nullif(market.subject, ''), 'Marché public'), match.locator
    FROM (
        SELECT party.* FROM ingestion.public_contract_party AS party
        WHERE registry_type = 'siren' AND party.siren = registry_number AND party.identifier_valid
        UNION ALL
        SELECT party.* FROM ingestion.public_contract_party AS party
        WHERE registry_type = 'siret' AND party.siret = registry_number AND party.identifier_valid
    ) AS match
    CROSS JOIN LATERAL (
        SELECT 1 FROM read_model.public_contract_party AS visible
        WHERE (visible.observation_id, visible.party_ordinal) = (match.observation_id, match.party_ordinal)
        LIMIT 1
    ) AS active_party
    CROSS JOIN LATERAL (
        SELECT visible.subject FROM read_model.public_contract_evidence AS visible
        WHERE visible.observation_id = match.observation_id
        LIMIT 1
    ) AS market
    LIMIT 1;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.search_contract_organizations(
    terms text, registry_number text, after_id uuid, page_size integer)
RETURNS TABLE (organization_id uuid, observation_id bigint, label text, locator text)
LANGUAGE plpgsql STABLE AS $$
DECLARE
    candidate record;
    emitted integer := 0;
BEGIN
    IF page_size < 1 THEN RETURN; END IF;

    FOR candidate IN
        SELECT identity.entity_id, attested.number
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
                THEN CASE WHEN cardinality(identifiers.sirets) = 1 THEN identifiers.sirets[1] END
                ELSE CASE WHEN cardinality(identifiers.sirens) = 1 THEN identifiers.sirens[1] END
            END AS number
        ) AS attested
        WHERE identity.kind = 'organization' AND organization.invalid_siret IS NOT TRUE
          AND cardinality(organization.registry_identifiers) > 0 AND attested.number IS NOT NULL
          AND (after_id IS NULL OR identity.entity_id > after_id)
          AND ((registry_number IS NULL AND (terms IS NULL
                    OR to_tsvector('simple', identity.normalized_name) @@ to_tsquery('simple', terms)))
               OR attested.number = registry_number
               OR (length(registry_number) = 9 AND left(attested.number, 9) = registry_number)
               OR (length(registry_number) = 14 AND attested.number = left(registry_number, 9)))
        ORDER BY identity.entity_id
    LOOP
        IF read_model.search_identity_is_current(candidate.entity_id)
            AND EXISTS (SELECT FROM read_model.resolve_graph_node(candidate.entity_id))
        THEN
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
        END IF;
    END LOOP;
END;
$$;
