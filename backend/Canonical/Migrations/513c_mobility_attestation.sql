-- A published autonomous exercise depends on both blind readings of the same input.
-- Keep the existing single admission per generation and its independent source proof.
ALTER TABLE knowledge.document_analysis_binding
    ADD COLUMN mobility_attestation_binding_id uuid REFERENCES knowledge.document_analysis_binding(binding_id),
    ADD CHECK (mobility_attestation_binding_id IS NULL OR (
        kind = 'hatvp-mobility-opinions' AND admitted_batch_id IS NOT NULL
        AND mobility_attestation_binding_id <> binding_id));
CREATE INDEX mobility_attestation_binding ON knowledge.document_analysis_binding(mobility_attestation_binding_id)
    WHERE mobility_attestation_binding_id IS NOT NULL;

-- A private withdrawal of either answer must revoke the resulting admission.
-- Extend the matcher used by the existing withdrawal/redaction pipeline so both
-- affected bindings are handled in its original transaction.
DO $migration$
BEGIN
    EXECUTE replace(pg_get_functiondef('knowledge.hatvp_analysis_binding_withdrawal_matches(bigint,text,text,text,uuid,text,text,text)'::regprocedure),
        'FUNCTION knowledge.hatvp_analysis_binding_withdrawal_matches(',
        'FUNCTION knowledge.hatvp_analysis_direct_binding_withdrawal_matches(');
END;
$migration$;

CREATE OR REPLACE FUNCTION knowledge.hatvp_analysis_binding_withdrawal_matches(opinion_id bigint, request_key text,
    document_version text, digest text, attempt_id uuid, withdrawn_source text, withdrawn_scope text, withdrawn_key text)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT knowledge.hatvp_analysis_direct_binding_withdrawal_matches($1, $2, $3, $4, $5, $6, $7, $8)
    OR EXISTS (
        SELECT FROM knowledge.document_analysis_binding admitted
        JOIN knowledge.document_analysis_binding witness ON witness.binding_id = admitted.mobility_attestation_binding_id
        WHERE (admitted.catalogue_observation_id, admitted.request_key, admitted.document_version,
               admitted.document_sha256, admitted.attempt_id) = ($1, $2, $3, $4, $5)
          AND knowledge.hatvp_analysis_direct_binding_withdrawal_matches(witness.catalogue_observation_id,
              witness.request_key, witness.document_version, witness.document_sha256, witness.attempt_id, $6, $7, $8)
    );
$$;
