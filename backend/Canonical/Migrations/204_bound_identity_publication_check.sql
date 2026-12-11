-- Apply the publication decision to each checked pair without expanding
-- the documentary union again in queries for an ordinary, uncontested link.
CREATE FUNCTION read_model.identity_link_allows_publication(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    projected record;
BEGIN
    SELECT anchor.canonical_id, anchor.can_form_cycle INTO projected
    FROM knowledge.identity_publication_anchor AS anchor WHERE anchor.alias_id = alias;
    IF NOT FOUND OR projected.canonical_id IS NOT NULL AND projected.canonical_id <> canonical THEN
        RETURN false;
    END IF;
    IF projected.can_form_cycle AND read_model.identity_link_closes_cycle(canonical, alias) THEN
        RETURN false;
    END IF;
    IF projected.canonical_id IS NOT NULL THEN
        RETURN true;
    END IF;

    RETURN NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS competing
        CROSS JOIN LATERAL (
            SELECT FROM read_model.visible_identity_link AS visible
            WHERE (visible.alias_id, visible.canonical_id) = (competing.alias_id, competing.canonical_id)
            LIMIT 1
        ) AS checked
        WHERE competing.alias_id = alias AND competing.canonical_id <> canonical
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT link.*
FROM read_model.visible_identity_link AS link
WHERE read_model.identity_link_allows_publication(link.canonical_id, link.alias_id);

CREATE OR REPLACE FUNCTION read_model.identity_anchor(requested_id uuid)
RETURNS uuid LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    projected_anchor uuid;
    can_form_cycle boolean;
    visible_anchor uuid;
BEGIN
    SELECT projected.canonical_id, projected.can_form_cycle INTO projected_anchor, can_form_cycle
    FROM knowledge.identity_publication_anchor AS projected WHERE projected.alias_id = requested_id;
    IF NOT FOUND THEN
        RETURN requested_id;
    END IF;

    IF projected_anchor IS NOT NULL AND NOT can_form_cycle THEN
        IF NOT EXISTS (
            SELECT FROM knowledge.identity_publication_link
            WHERE alias_id = requested_id AND method <> 'exact_provider_id'
        ) THEN
            SELECT link.canonical_id INTO visible_anchor
            FROM read_model.assemblee_identity_link_evidence AS link
            WHERE (link.alias_id, link.canonical_id) = (requested_id, projected_anchor)
              AND NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
            LIMIT 1;
        ELSE
            SELECT link.canonical_id INTO visible_anchor
            FROM read_model.visible_identity_link AS link
            WHERE (link.alias_id, link.canonical_id) = (requested_id, projected_anchor)
            LIMIT 1;
        END IF;
    ELSE
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.identity_link AS link WHERE link.alias_id = requested_id
        LIMIT 1;
    END IF;

    RETURN coalesce(visible_anchor, requested_id);
END;
$$;
