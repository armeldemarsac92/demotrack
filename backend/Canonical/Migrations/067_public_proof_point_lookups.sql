CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF EXISTS (SELECT FROM read_model.search_contract_party('siren', requested_siren))
        OR ingestion.legal_unit_has_directory_attestation(requested_siren) THEN
        RETURN true;
    END IF;

    RETURN EXISTS (
        SELECT FROM ingestion.bodacc_mandate_check AS candidate
        JOIN LATERAL (
            SELECT 1 FROM read_model.bodacc_mandate WHERE batch_id = candidate.batch_id LIMIT 1
        ) AS mandate ON true
        WHERE candidate.siren = requested_siren AND candidate.outcome = 'confirmed'
    );
END;
$$;

CREATE FUNCTION read_model.position_proof_is_public(proof_id bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    RETURN EXISTS (SELECT FROM read_model.position WHERE observation_id = proof_id);
END;
$$;
