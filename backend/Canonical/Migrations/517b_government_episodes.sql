-- The final publication decision for an archived receipt consults competing
-- links, including current government appointments. Only its independent
-- documentary support may be read while evaluating those same links.
CREATE VIEW read_model.archived_government_support AS
SELECT * FROM read_model.archived_government_dossier WHERE false;
DO $$
BEGIN
    IF to_regclass('read_model.government_identity_proof') IS NULL THEN RETURN; END IF;

    CREATE OR REPLACE VIEW read_model.archived_government_support AS
    SELECT proof.canonical_id, proof.alias_id, proof.jorf_id AS appointed_id, proof.hatvp_id AS declarant_id,
           proof.dila_observation_id AS assignment_id, proof.jorf_observation_id AS appointment_id,
           proof.hatvp_observation_id AS mandate_id, proof.hatvp_declaration_observation_id AS filing_id,
           proof.reference_id, proof.official_reference, proof.starts_on, proof.uses_signature,
           CASE WHEN proof.uses_signature THEN ingestion.silent_act_articles(proof.jorf_observation_id) END AS silent_act_articles,
           1 AS rule_version
    FROM read_model.government_identity_proof proof
    WHERE NOT EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence nominal
        WHERE (nominal.canonical_id, nominal.alias_id) = (proof.canonical_id, proof.alias_id)
    );

    CREATE OR REPLACE VIEW read_model.archived_government_dossier AS
    SELECT * FROM read_model.archived_government_support proof
    WHERE read_model.identity_link_allows_publication(proof.canonical_id, proof.alias_id);
END;
$$;

-- Archived episodes remain independent evidence for the same identity.
-- They veto a different representative or an incompatible direction, just
-- like the other published anchors. A dossier can never grant its own rights.
CREATE OR REPLACE FUNCTION read_model.government_dossier_publishable(canonical uuid, appointed uuid, declarant uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF NOT read_model.government_dossier_allowed(canonical, appointed, declarant) THEN
        RETURN false;
    END IF;
    IF NOT EXISTS (
        SELECT FROM knowledge.public_link_candidate other
        WHERE other.alias_id = canonical OR other.canonical_id IN (appointed, declarant)
           OR (other.alias_id IN (appointed, declarant) AND other.canonical_id <> canonical)
    ) THEN
        RETURN true;
    END IF;
    RETURN NOT EXISTS (
        SELECT FROM (
            SELECT canonical_id, alias_id FROM read_model.prior_person_anchor
            UNION ALL
            SELECT canonical_id, alias_id FROM read_model.archived_government_support
        ) other
        WHERE other.alias_id = canonical OR other.canonical_id IN (appointed, declarant)
           OR (other.alias_id IN (appointed, declarant) AND other.canonical_id <> canonical)
    );
END;
$$;

-- If a receipt is also admissible under the current rule, show its four
-- original pieces once. A second filing or a later appointment is distinct.
CREATE OR REPLACE VIEW read_model.government_dossier AS
SELECT * FROM read_model.archived_government_dossier
UNION ALL
SELECT d.canonical_id, member.alias_id, d.appointed_id, d.declarant_id,
       d.assignment_id, d.appointment_id, d.mandate_id, d.filing_id,
       d.reference_id, d.official_reference, d.starts_on, d.uses_signature, d.silent_act_articles, d.rule_version
FROM read_model.current_government_resolution d
CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
WHERE d.state = 'confirmed'
  AND read_model.government_dossier_publishable(d.canonical_id, d.appointed_id, d.declarant_id)
  AND NOT EXISTS (
      SELECT FROM read_model.archived_government_support old
      -- The same assignment and appointment must still identify one another.
      WHERE (old.assignment_id = d.assignment_id AND old.appointment_id <> d.appointment_id)
         OR (old.appointment_id = d.appointment_id AND old.assignment_id <> d.assignment_id)
         OR (old.canonical_id, old.alias_id, old.assignment_id, old.appointment_id, old.mandate_id, old.filing_id) =
            (d.canonical_id, member.alias_id, d.assignment_id, d.appointment_id, d.mandate_id, d.filing_id)
  );

-- Re-evaluate the earlier decisions from the eligible observations, including
-- pairs previously classified as ambiguous only because they had two episodes.
INSERT INTO operations.government_dossier_recovery(pending)
SELECT true WHERE EXISTS (SELECT FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL)
ON CONFLICT DO NOTHING;
