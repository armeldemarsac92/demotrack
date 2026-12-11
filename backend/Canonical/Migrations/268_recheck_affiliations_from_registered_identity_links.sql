ALTER TABLE knowledge.identity_publication_proof_adapter ADD COLUMN official_affiliation_competitor_view regclass;
ALTER TABLE knowledge.identity_publication_proof_adapter ADD CHECK (
    method <> 'official_position_affiliation' OR official_affiliation_competitor_view IS NULL
);

UPDATE knowledge.identity_publication_proof_adapter
SET official_affiliation_competitor_view = 'read_model.lobbying_documented_identity_proof'::regclass
WHERE method = 'documented_lobbying_career';

CREATE TABLE knowledge.official_affiliation_link_recheck (
    alias_id uuid PRIMARY KEY REFERENCES knowledge.identity (id)
);

CREATE OR REPLACE FUNCTION knowledge.official_position_has_competing_link(claimant uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    competitor record;
    supported boolean;
BEGIN
    FOR competitor IN
        SELECT link.canonical_id, adapter.official_affiliation_competitor_view AS proof_view
        FROM knowledge.identity_publication_link AS link
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE link.alias_id = alias AND link.canonical_id <> claimant
          AND adapter.official_affiliation_competitor_view IS NOT NULL
    LOOP
        IF NOT read_model.identity_link_excluded(competitor.canonical_id, alias) THEN
            EXECUTE format('SELECT EXISTS (SELECT FROM %s WHERE (canonical_id, alias_id) = ($1, $2))', competitor.proof_view)
                INTO supported USING competitor.canonical_id, alias;
            IF supported THEN
                RETURN true;
            END IF;
        END IF;
    END LOOP;
    RETURN false;
END;
$$;

CREATE FUNCTION knowledge.queue_official_affiliation_after_identity_links() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
    WITH RECURSIVE affected(id) AS (
        SELECT endpoint.id FROM changed_identity_links AS edge
        CROSS JOIN LATERAL (VALUES (edge.canonical_id), (edge.alias_id)) AS endpoint(id)
        WHERE EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL)
        UNION
        SELECT adjacent.id FROM affected
        CROSS JOIN LATERAL (
            SELECT canonical_id AS id FROM knowledge.identity_publication_link WHERE alias_id = affected.id
            UNION
            SELECT alias_id FROM knowledge.identity_publication_link WHERE canonical_id = affected.id
        ) AS adjacent
    ), changed_aliases AS (
        SELECT link.alias_id FROM changed_identity_links AS link
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE adapter.official_affiliation_competitor_view IS NOT NULL
        UNION
        SELECT link.alias_id FROM affected
        JOIN knowledge.identity_publication_link AS link ON affected.id IN (link.canonical_id, link.alias_id)
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE adapter.official_affiliation_competitor_view IS NOT NULL
          AND NOT EXISTS (
              SELECT FROM changed_identity_links AS affiliation
              WHERE affiliation.method = 'official_position_affiliation' AND affiliation.alias_id = link.alias_id
          )
    )
    SELECT alias_id FROM changed_aliases ORDER BY alias_id
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_official_affiliation_identity_link_insert
AFTER INSERT ON knowledge.identity_publication_link REFERENCING NEW TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_official_affiliation_after_identity_links();

CREATE TRIGGER queue_official_affiliation_identity_link_delete
AFTER DELETE ON knowledge.identity_publication_link REFERENCING OLD TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_official_affiliation_after_identity_links();

CREATE FUNCTION knowledge.queue_official_affiliation_after_identity_exclusion() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    -- Projections hold the resolution lock before enqueuing the same aliases.
    PERFORM pg_advisory_xact_lock(501794120947239668);
    INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
    SELECT DISTINCT link.alias_id
    FROM knowledge.identity AS left_person
    CROSS JOIN knowledge.identity AS right_person
    JOIN knowledge.identity_publication_link AS link ON link.alias_id IN (left_person.id, right_person.id)
        OR link.canonical_id IN (left_person.id, right_person.id)
    JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
    WHERE (left_person.source, left_person.kind, left_person.source_entity_id) = (NEW.left_source, 'person', NEW.left_id)
      AND (right_person.source, right_person.kind, right_person.source_entity_id) = (NEW.right_source, 'person', NEW.right_id)
      AND adapter.official_affiliation_competitor_view IS NOT NULL
    ORDER BY link.alias_id
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_official_affiliation_identity_exclusion
AFTER INSERT OR UPDATE OF restored_at ON knowledge.identity_exclusion
FOR EACH ROW EXECUTE FUNCTION knowledge.queue_official_affiliation_after_identity_exclusion();

-- A competing link can have prevented the official rule from recording any decision.
-- Look at the submitted and last projected editions even when a candidate row is absent.
CREATE FUNCTION knowledge.official_affiliation_link_waits_for_projection(requested_alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    WITH global_editions AS (
        SELECT DISTINCT ON (batch.source) batch.id, batch.source, batch.revision
        FROM ingestion.batch AS batch WHERE batch.publication_scope = ''
        ORDER BY batch.source, batch.revision DESC
    ), pending_editions AS (
        SELECT current.source, current.id, projected.revision AS previous_revision
        FROM global_editions AS current
        LEFT JOIN knowledge.source_projection AS projected USING (source)
        WHERE current.revision IS DISTINCT FROM projected.revision
        UNION ALL
        SELECT accepted.source, batch.id, projected.revision
        FROM ingestion.source_scope AS accepted
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (accepted.source, accepted.revision)
        LEFT JOIN knowledge.scope_projection AS projected ON (projected.source, projected.scope) = (accepted.source, accepted.scope)
        WHERE accepted.revision IS DISTINCT FROM projected.revision
    ), pending_positions AS MATERIALIZED (
        SELECT batch.source, role.affiliation_identity_role, role.position_kind, role.normalized_title,
               person.source_entity_id, person.normalized_name
        FROM pending_editions AS pending
        JOIN ingestion.batch AS batch ON batch.source = pending.source
            AND (batch.id = pending.id OR batch.revision = pending.previous_revision)
        JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
        JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (batch.id, role.person_key)
        WHERE role.affiliation_identity_role IS NOT NULL
    )
    SELECT EXISTS (
        SELECT FROM knowledge.identity AS subject
        JOIN pending_positions AS pending ON (pending.source, pending.source_entity_id) = (subject.source, subject.source_entity_id)
        WHERE subject.id = requested_alias AND pending.affiliation_identity_role = 'mention'
    ) OR EXISTS (
        SELECT FROM knowledge.official_affiliation_matching_input AS mention
        JOIN pending_positions AS pending ON (pending.normalized_name, pending.normalized_title) =
            (mention.person_name, mention.normalized_title)
        WHERE mention.person_id = requested_alias AND mention.affiliation_identity_role = 'mention'
          AND pending.affiliation_identity_role = 'reference' AND pending.source <> mention.source
          AND (pending.position_kind = 'elected_mandate') = mention.elected_mandate
    );
$$;

-- Revisit existing exclusions under the same competition rule used for new decisions.
INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
SELECT DISTINCT link.alias_id
FROM knowledge.identity_publication_link AS link
JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
WHERE adapter.official_affiliation_competitor_view IS NOT NULL
  AND read_model.identity_link_excluded(link.canonical_id, link.alias_id);
