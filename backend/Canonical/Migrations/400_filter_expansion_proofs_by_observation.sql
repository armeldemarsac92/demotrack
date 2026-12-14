-- Only the restored schema has the additional corporate and procurement proofs.
DO $migration$
BEGIN
    IF to_regclass('knowledge.corporate_mandate_organization') IS NULL THEN
        RETURN;
    END IF;

    -- Test the binding by its key before validating any corporate mandates.
    CREATE OR REPLACE VIEW read_model.graph_relation AS
    SELECT e.*, read_model.public_graph_relationship_type(e) AS public_type,
           EXISTS (SELECT FROM read_model.consolidated_graph_position AS pair
                   WHERE pair.supporting_edge_id = e.edge_id) AS corroborates
    FROM read_model.graph_edge AS e
    WHERE read_model.ordinary_graph_edge_is_public(e)
      AND CASE WHEN e.relationship_type = 'MANAGES' AND EXISTS (
          SELECT FROM knowledge.corporate_mandate_organization AS binding
          WHERE binding.position_observation_id = e.observation_id
      ) THEN NOT EXISTS (
          SELECT FROM read_model.corporate_mandate_graph_proof AS mandate
          WHERE (mandate.edge_id, mandate.claim_observation_id) = (e.edge_id, e.observation_id)
      ) ELSE true END;

    -- A valid directory witness is sufficient. Keep the independent fallbacks.
    CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text)
    RETURNS boolean
    LANGUAGE plpgsql
    STABLE STRICT
    AS $function$
    BEGIN
        IF ingestion.legal_unit_has_directory_attestation(requested_siren) THEN
            RETURN true;
        END IF;
        IF EXISTS (SELECT FROM read_model.search_contract_party('siren', requested_siren)) THEN
            RETURN true;
        END IF;

        RETURN EXISTS (
            SELECT FROM ingestion.bodacc_mandate_check AS candidate
            JOIN LATERAL (
                SELECT 1 FROM read_model.bodacc_mandate WHERE batch_id = candidate.batch_id LIMIT 1
            ) AS mandate ON true
            WHERE candidate.siren = requested_siren AND candidate.outcome = 'confirmed'
        ) OR EXISTS (
            SELECT FROM ingestion.verified_hatvp_municipal_mandate AS mandate
            JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope) = ('entreprises', mandate.siren)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (accepted.source, accepted.scope, accepted.revision)
            JOIN ingestion.legal_unit_observation AS unit ON (unit.batch_id, unit.siren) = (batch.id, mandate.siren)
            WHERE mandate.siren = requested_siren AND unit.outcome = 'checked' AND unit.legal_form = '7210'
              AND unit.administrative_state = 'A' AND unit.created_on <= mandate.starts_on
        );
    END;
    $function$;
END;
$migration$;
