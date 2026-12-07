CREATE INDEX projected_identity_search_name_idx
    ON read_model.projected_identity USING gin (to_tsvector('simple', normalized_name));

CREATE INDEX projected_identity_source_entity_id_idx
    ON read_model.projected_identity (source_entity_id, entity_id);

CREATE FUNCTION read_model.search_contract_organizations(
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
               (attested.number = registry_number OR (length(registry_number) = 9 AND left(attested.number, 9) = registry_number))))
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
