-- Historical installations already publish these three types. A clean database
-- must not issue a permalink before it has a corresponding public projection.
DO $migration$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE VIEW read_model.source_excerpt AS
            SELECT NULL::bigint AS observation_id, NULL::text AS kind, NULL::date AS published_on,
                   NULL::text AS context_locator, NULL::text AS excerpt, NULL::text AS filed_at
            WHERE false;
    ELSE
        CREATE VIEW read_model.source_excerpt AS
            SELECT decision.observation_id, 'decision'::text AS kind, decision.published_on,
                   decision.context_locator, decision.excerpt, NULL::text AS filed_at
            FROM read_model.nominal_decision AS decision
            WHERE decision.publication_scope <> '' OR EXISTS (
                SELECT FROM read_model.resolve_public_graph_node(decision.subject_id)
            )
            UNION ALL
            SELECT observation_id, 'interest', NULL, NULL, issuer_name, filed_value
            FROM read_model.interest
            UNION ALL
            SELECT observation_id, 'declaration', NULL, NULL, NULL, filed_value
            FROM read_model.declaration;
    END IF;
END
$migration$;
