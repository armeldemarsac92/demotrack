CREATE INDEX IF NOT EXISTS projected_identity_directory_people_idx
    ON read_model.projected_identity (normalized_name COLLATE "C", entity_id) WHERE kind = 'person';

-- A complete edition can retain already projected rows from earlier editions.
-- Documentary scopes must match the published revision exactly.
CREATE VIEW read_model.directory_current_revision AS
SELECT batch.source, batch.revision
FROM knowledge.published_revision AS published
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope) = (published.source, published.scope)
    AND (batch.revision = published.revision OR (published.scope = '' AND batch.revision < published.revision))
WHERE published.visible;

-- The retained stock has additional documentary projections. Reuse their public readers when installed.
DO $migration$
BEGIN
    IF to_regprocedure('read_model.resolve_graph_node(uuid)') IS NOT NULL THEN
        CREATE VIEW read_model.directory_alias_candidate AS
        SELECT alias_id FROM knowledge.identity_publication_anchor;

        CREATE FUNCTION read_model.directory_visible_anchor(identity_id uuid) RETURNS uuid
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT coalesce(
                (SELECT resolved.entity_id FROM read_model.resolve_graph_node(identity_id) AS resolved),
                identity_id)
        $function$;

        CREATE FUNCTION read_model.directory_source_proof_is_public(entry read_model.projected_identity) RETURNS boolean
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT read_model.identity_source_proof_is_public(entry)
        $function$;

        CREATE FUNCTION read_model.directory_identity_state(identity_id uuid) RETURNS text
        LANGUAGE sql STABLE STRICT SET jit = off AS $function$
            SELECT CASE WHEN EXISTS (
                            SELECT FROM read_model.identity AS entry
                            WHERE entry.entity_id = identity_id AND entry.identity_state = 'provisional'
                        ) THEN 'provisional'
                        WHEN read_model.identity_has_confirmed_alias(identity_id) THEN 'corroborated'
                        ELSE 'source_identity' END
        $function$;

        CREATE FUNCTION read_model.directory_decision_subtitle(identity_id uuid) RETURNS text
        LANGUAGE sql STABLE STRICT SET jit = off AS $function$
            SELECT decision.title
            FROM read_model.nominal_decision AS decision
            WHERE decision.subject_id = identity_id
              AND (decision.source, decision.revision) IN (SELECT source, revision FROM read_model.directory_current_revision)
              AND EXISTS (SELECT FROM ingestion.public_observation_by_id(decision.observation_id) AS proof)
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation_document AS linked
                  JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                  WHERE linked.observation_id = decision.observation_id
              )
            ORDER BY decision.published_on DESC NULLS LAST, decision.observation_id DESC
            LIMIT 1
        $function$;
    ELSE
        CREATE VIEW read_model.directory_alias_candidate AS
        SELECT NULL::uuid AS alias_id WHERE false;

        CREATE FUNCTION read_model.directory_visible_anchor(identity_id uuid) RETURNS uuid
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT identity_id
        $function$;

        CREATE FUNCTION read_model.directory_source_proof_is_public(entry read_model.projected_identity) RETURNS boolean
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT true
        $function$;

        CREATE FUNCTION read_model.directory_identity_state(identity_id uuid) RETURNS text
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT 'source_identity'::text
        $function$;

        CREATE FUNCTION read_model.directory_decision_subtitle(identity_id uuid) RETURNS text
        LANGUAGE sql STABLE STRICT AS $function$
            SELECT NULL::text
        $function$;

        CREATE FUNCTION read_model.career_position_is_public(position_id bigint) RETURNS boolean
        LANGUAGE sql STABLE STRICT SET jit = off AS $function$
            SELECT EXISTS (
                SELECT FROM read_model.projected_position AS position
                JOIN ingestion.public_observation AS proof ON proof.id = position.observation_id
                WHERE position.observation_id = position_id
                  AND (position.source, position.revision) IN (
                      SELECT source, revision FROM read_model.directory_current_revision
                  )
                  AND EXISTS (SELECT FROM read_model.identity WHERE entity_id = position.person_id)
                  AND (position.organization_id IS NULL OR EXISTS (
                      SELECT FROM read_model.identity WHERE entity_id = position.organization_id
                  ))
            )
        $function$;
    END IF;
END
$migration$;
