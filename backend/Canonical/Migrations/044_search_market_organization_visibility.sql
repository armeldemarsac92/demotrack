CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF EXISTS (SELECT FROM read_model.search_contract_party('siren', requested_siren))
        OR ingestion.legal_unit_has_directory_attestation(requested_siren) THEN
        RETURN true;
    END IF;

    IF NOT EXISTS (SELECT FROM ingestion.bodacc_mandate_check AS candidate
                   WHERE candidate.siren = requested_siren AND candidate.outcome = 'confirmed') THEN
        RETURN false;
    END IF;

    RETURN EXISTS (SELECT FROM read_model.bodacc_mandate AS mandate WHERE mandate.siren = requested_siren);
END;
$$;

CREATE OR REPLACE FUNCTION read_model.search_contract_organizations(
    terms text, registry_number text, after_id uuid, page_size integer)
RETURNS TABLE (organization_id uuid, observation_id bigint, label text, locator text)
LANGUAGE plpgsql STABLE AS $$
DECLARE
    candidate record;
    market record;
    emitted integer := 0;
BEGIN
    IF page_size < 1 THEN RETURN; END IF;

    FOR candidate IN
        SELECT identity.entity_id, identity.observation_id, identity.source, attested.number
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
          AND identity.source IN ('dila', 'lobbying', 'entreprises')
          AND cardinality(organization.registry_identifiers) > 0 AND attested.number IS NOT NULL
          AND (after_id IS NULL OR identity.entity_id > after_id)
          AND ((registry_number IS NULL AND (terms IS NULL
                    OR to_tsvector('simple', identity.normalized_name) @@ to_tsquery('simple', terms)))
               OR attested.number = registry_number
               OR (length(registry_number) = 9 AND left(attested.number, 9) = registry_number)
               OR (length(registry_number) = 14 AND attested.number = left(registry_number, 9)))
        ORDER BY identity.entity_id
    LOOP
        IF NOT read_model.search_identity_is_current(candidate.entity_id) THEN
            CONTINUE;
        END IF;

        SELECT proof.* INTO market
        FROM read_model.search_contract_party(
            CASE WHEN length(candidate.number) = 14 OR length(registry_number) = 14 THEN 'siret' ELSE 'siren' END,
            CASE WHEN length(registry_number) = 14 THEN registry_number ELSE candidate.number END
        ) AS proof;

        -- The active market proof already attests the registration used for this match.
        IF FOUND AND EXISTS (SELECT FROM ingestion.public_observation AS evidence
                             WHERE evidence.id = candidate.observation_id AND evidence.kind = 'organization')
            AND (candidate.source <> 'entreprises' OR EXISTS (
                SELECT FROM read_model.legal_unit_status AS status
                WHERE status.siren = candidate.number AND status.outcome = 'checked'
            ))
        THEN
            RETURN QUERY SELECT candidate.entity_id, market.observation_id, market.label, market.locator;
            emitted := emitted + 1;
            EXIT WHEN emitted >= page_size;
        END IF;
    END LOOP;
END;
$$;
