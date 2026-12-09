-- Seed the report witness projection when upgrading a corpus with mobility opinions.
INSERT INTO knowledge.identity_proof_recheck (requested)
SELECT true
WHERE EXISTS (
    SELECT FROM knowledge.scope_projection WHERE source = 'hatvp-mobility-opinions'
)
ON CONFLICT DO NOTHING;
