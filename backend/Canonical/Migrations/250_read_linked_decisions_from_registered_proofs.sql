ALTER TABLE knowledge.identity_publication_proof_adapter ADD COLUMN linked_decision_view regclass;

-- A dossier can attest a decision through more than one identity link.
-- Expand every current dossier here so a shared companion cannot hide another
-- dossier's decision when its other link is unavailable.
CREATE VIEW read_model.government_linked_decision_evidence AS
SELECT dossier.claimant_id AS canonical_id, member.alias_id, proof.jorf_observation_id AS decision_observation_id
FROM (
    SELECT DISTINCT candidate.claimant_id, candidate.subject_id
    FROM knowledge.identity_candidate AS candidate
    WHERE (candidate.method, candidate.rule_version, candidate.state) = ('government_appointment', 1, 'confirmed')
) AS dossier
CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(dossier.subject_id) AS proof
CROSS JOIN LATERAL (VALUES (proof.hatvp_id), (proof.jorf_id)) AS member(alias_id)
WHERE proof.canonical_id = dossier.claimant_id
  AND NOT read_model.identity_link_excluded(dossier.claimant_id, proof.hatvp_id)
  AND NOT read_model.identity_link_excluded(dossier.claimant_id, proof.jorf_id)
  AND NOT EXISTS (
      SELECT FROM read_model.nominal_identity_link_evidence AS nominal
      WHERE (nominal.canonical_id, nominal.alias_id) = (dossier.claimant_id, member.alias_id)
  );

UPDATE knowledge.identity_publication_proof_adapter AS adapter
SET linked_decision_view = registered.proof_view
FROM (VALUES
    ('nominal_document', 'read_model.nominal_identity_publication_proof'::regclass),
    ('government_appointment', 'read_model.government_linked_decision_evidence'::regclass)
) AS registered(method, proof_view)
WHERE adapter.method = registered.method;

CREATE OR REPLACE FUNCTION read_model.identity_decision_ids_from(anchor uuid, cursor_id bigint)
RETURNS SETOF bigint LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    adapter record;
    adapter_decisions bigint[];
    decisions bigint[] := '{}';
BEGIN
    FOR adapter IN
        SELECT registered.method, registered.linked_decision_view
        FROM knowledge.identity_publication_proof_adapter AS registered
        WHERE registered.linked_decision_view IS NOT NULL AND EXISTS (
            SELECT FROM knowledge.identity_publication_link AS projected
            WHERE (projected.canonical_id, projected.method) = (anchor, registered.method)
        )
    LOOP
        EXECUTE format($query$
            SELECT ARRAY(
                SELECT DISTINCT proof.decision_observation_id
                FROM knowledge.identity_publication_link AS projected
                JOIN %s AS proof USING (canonical_id, alias_id)
                WHERE (projected.canonical_id, projected.method) = ($1, $2)
                  AND proof.decision_observation_id > $3
                  AND NOT read_model.identity_link_excluded(projected.canonical_id, projected.alias_id)
                  AND read_model.identity_link_allows_publication(projected.canonical_id, projected.alias_id)
            )
            $query$, adapter.linked_decision_view)
        INTO adapter_decisions USING anchor, adapter.method, cursor_id;

        decisions := decisions || adapter_decisions;
    END LOOP;

    RETURN QUERY SELECT DISTINCT decision.id FROM unnest(decisions) AS decision(id);
END;
$$;
