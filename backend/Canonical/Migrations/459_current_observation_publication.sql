-- Current scopes and specifically disclosed pieces are independent permissions.
-- Resolution history does not authorize either of them.
DROP VIEW read_model.career_revision;

CREATE FUNCTION read_model.observation_is_published(proof_id bigint)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    edition record;
BEGIN
    SELECT b.id, b.source, b.revision, b.publication_scope, b.native_publication INTO edition
    FROM ingestion.public_observation AS o JOIN ingestion.batch AS b ON b.id = o.batch_id
    WHERE o.id = proof_id;

    IF NOT FOUND THEN
        RETURN false;
    END IF;
    IF edition.publication_scope <> '' AND NOT EXISTS (
        SELECT FROM ingestion.source_scope s
        WHERE (s.source, s.scope, s.revision) = (edition.source, edition.publication_scope, edition.revision)
    ) THEN
        RETURN false;
    END IF;
    IF EXISTS (
        SELECT FROM read_model.directory_current_revision AS p
        WHERE (p.source, p.revision) = (edition.source, edition.revision)
    ) THEN
        RETURN true;
    END IF;

    -- The restored publisher also releases individual pieces with an active
    -- public identity proof. This never covers a sibling or a private lead.
    IF edition.publication_scope = '' OR edition.native_publication OR edition.source = 'entreprises'
       OR starts_with(edition.publication_scope, 'reading:')
       OR to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN false;
    END IF;
    RETURN EXISTS (
        SELECT FROM knowledge.career_piece AS c
        WHERE proof_id IN (c.canonical_observation_id, c.witness, c.employment, c.employer, c.former, c.branch)
          AND EXISTS (
              SELECT FROM read_model.career_identity AS release
              WHERE (release.canonical_id, release.alias_id) = (c.canonical_id, c.alias_id)
                AND (release.canonical_observation_id, release.alias_observation_id)
                  = (c.canonical_observation_id, c.alias_observation_id) OFFSET 0)
          AND EXISTS (SELECT FROM knowledge.batch_publication WHERE batch_id = edition.id)
          AND EXISTS (
              SELECT FROM knowledge.scope_projection AS p
              WHERE (p.source, p.scope, p.revision) = (edition.source, edition.publication_scope, edition.revision))
          AND (SELECT bool_or(a.withdrawn_at IS NULL)
               FROM knowledge.document_analysis_binding AS a WHERE a.admitted_batch_id = edition.id) IS NOT FALSE
    );
END;
$$;

CREATE VIEW read_model.published_identity AS
SELECT i.* FROM read_model.identity AS i
WHERE CASE WHEN i.source = 'entreprises'
           THEN read_model.search_registration(i.observation_id, i.source_entity_id)
           ELSE read_model.observation_is_published(i.observation_id) END;

-- The restored resolvers already fall back to the requested identity if a
-- preferred anchor is hidden. Check both identities against the same rule.
DO $$
DECLARE
    edge regprocedure := to_regprocedure('read_model.graph_edge_is_public(read_model.graph_edge)');
    guard text := 'read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)';
    resolver regprocedure;
    body text;
BEGIN
    IF edge IS NULL THEN
        RETURN;
    END IF;
    IF strpos(pg_get_functiondef(edge), guard) = 0 THEN
        RAISE EXCEPTION 'Missing graph publication check';
    END IF;
    EXECUTE replace(pg_get_functiondef(edge), guard, 'read_model.observation_is_published((edge).observation_id)');
    FOREACH resolver IN ARRAY ARRAY['read_model.resolve_graph_node(uuid)'::regprocedure,
                                    'read_model.resolve_public_graph_node(uuid)'::regprocedure]
    LOOP
        body := pg_get_functiondef(resolver);
        IF regexp_count(body, 'FROM read_model[.]identity AS visible') <> 2 THEN
            RAISE EXCEPTION 'Missing graph endpoint checks';
        END IF;
        EXECUTE replace(body, 'FROM read_model.identity AS visible', 'FROM read_model.published_identity AS visible');
    END LOOP;
END;
$$;
