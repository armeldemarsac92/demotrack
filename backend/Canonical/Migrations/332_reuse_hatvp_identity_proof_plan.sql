SELECT pg_advisory_xact_lock(501794120947239668);

SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

-- Keep the registered proof query and reuse its plan across pair lookups.
CREATE FUNCTION read_model.hatvp_parliament_identity_publication_proof_at(requested_canonical uuid, requested_alias uuid)
RETURNS SETOF read_model.visible_identity_link
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT proof.* FROM read_model.hatvp_parliament_identity_publication_proof AS proof
    WHERE (proof.canonical_id, proof.alias_id) = (requested_canonical, requested_alias);
END;
$$;

ALTER TABLE knowledge.identity_publication_proof_adapter ADD COLUMN pair_lookup regproc;

UPDATE knowledge.identity_publication_proof_adapter
SET pair_lookup = 'read_model.hatvp_parliament_identity_publication_proof_at'::regproc
WHERE method = 'exact_hatvp_parliament_declaration';

CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(
    canonical uuid, alias uuid, independent_only boolean, ignored_methods text[])
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    selected record;
BEGIN
    IF read_model.identity_link_excluded(canonical, alias, ignored_methods) THEN
        RETURN;
    END IF;

    FOR selected IN
        SELECT chosen.view_name,
               min(adapter.pair_lookup::oid) FILTER (WHERE chosen.view_name = adapter.proof_view)::regproc AS pair_lookup
        FROM knowledge.identity_publication_link AS projected
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        CROSS JOIN LATERAL (VALUES (
            CASE WHEN independent_only THEN coalesce(adapter.independent_proof_view, adapter.proof_view)
                 ELSE adapter.proof_view END
        )) AS chosen(view_name)
        WHERE (projected.canonical_id, projected.alias_id) = (canonical, alias)
          AND adapter.proof_view IS NOT NULL AND projected.method <> ALL(ignored_methods)
        GROUP BY chosen.view_name
    LOOP
        IF selected.pair_lookup IS NOT NULL THEN
            RETURN QUERY EXECUTE format(
                'SELECT * FROM %s($1, $2) AS proof WHERE proof.method <> ALL($3)', selected.pair_lookup
            ) USING canonical, alias, ignored_methods;
        ELSE
            RETURN QUERY EXECUTE format(
                'SELECT * FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = ($1, $2) AND proof.method <> ALL($3)',
                selected.view_name
            ) USING canonical, alias, ignored_methods;
        END IF;
    END LOOP;
END;
$$;
