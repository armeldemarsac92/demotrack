CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    -- Check the matching contract parties before opening their publication proofs.
    IF EXISTS (SELECT FROM read_model.search_contract_party('siren', requested_siren)) THEN
        RETURN true;
    END IF;

    IF ingestion.legal_unit_has_directory_attestation(requested_siren) THEN
        RETURN true;
    END IF;

    RETURN EXISTS (SELECT FROM read_model.bodacc_mandate AS mandate WHERE mandate.siren = requested_siren);
END;
$$;
