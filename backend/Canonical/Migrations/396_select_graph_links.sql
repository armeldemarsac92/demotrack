-- Start with the projected edge or confirmed decision. Looking up one
-- organisation must not validate the whole register.
CREATE OR REPLACE VIEW read_model.organization_registration AS
SELECT edge.*
FROM knowledge.organization_registration AS edge
CROSS JOIN LATERAL (
    SELECT FROM knowledge.organization_siren AS service
    WHERE (service.entity_id, service.observation_id, service.siren, service.purpose) =
          (edge.organization_id, edge.organization_observation_id, edge.siren, 'registration')
    LIMIT 1
) AS sponsor
CROSS JOIN LATERAL (
    SELECT FROM knowledge.verified_unit AS unit
    WHERE (unit.siren, unit.entity_id, unit.observation_id) =
          (edge.siren, edge.legal_unit_id, edge.legal_unit_observation_id)
    LIMIT 1
) AS registered;

CREATE OR REPLACE VIEW read_model.lobbying_legal_unit_identity_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id,
       d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
       d.reference_id AS siren
FROM knowledge.identity_candidate AS d
CROSS JOIN LATERAL (
    SELECT FROM knowledge.organization_siren AS sponsor
    WHERE (sponsor.entity_id, sponsor.observation_id, sponsor.siren, sponsor.purpose) =
          (d.subject_id, d.decision_observation_id, d.reference_id, 'identity')
    LIMIT 1
) AS registrant
CROSS JOIN LATERAL (
    SELECT FROM knowledge.verified_unit AS unit
    WHERE (unit.siren, unit.entity_id, unit.observation_id) =
          (d.reference_id, d.claimant_id, d.claim_observation_id)
    LIMIT 1
) AS registered
WHERE d.method = 'exact_legal_unit_siren' AND d.rule_version = 1 AND d.state = 'confirmed';

-- The restored schema also supplies public parliamentary, legal and
-- corporate relations. A new database only has positions and registrations.
DO $migration$
BEGIN
    IF to_regprocedure('read_model.resolve_public_graph_node(uuid)') IS NULL THEN
        CREATE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
        RETURNS TABLE(entity_id uuid, kind text, display_name text)
        LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
        DECLARE
            resolved uuid;
        BEGIN
            IF EXISTS (
                SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = requested_id
                  AND link.method = 'exact_legal_unit_siren' AND link.rule_version = 1 AND link.state = 'confirmed'
            ) THEN
                SELECT (array_agg(binding.alias_id))[1] INTO resolved
                FROM read_model.lobbying_legal_unit_identity_evidence AS binding
                WHERE binding.canonical_id = requested_id HAVING count(*) = 1;
            END IF;
            RETURN QUERY
            SELECT item.entity_id, item.kind, item.display_name
            FROM read_model.identity AS item
            JOIN knowledge.published_revision AS published USING (source, revision)
            WHERE item.entity_id = coalesce(resolved, requested_id) AND published.visible
            LIMIT 1;
            IF NOT FOUND THEN
                RETURN QUERY
                SELECT unit.entity_id, 'organization'::text, unit.display_name
                FROM knowledge.verified_unit AS unit WHERE unit.entity_id = requested_id;
            END IF;
        END;
        $$;

        CREATE VIEW read_model.graph_position_time AS
        SELECT observation_id, false AS temporal_conflict,
               NULL::text AS effective_from_raw, NULL::text AS effective_to_raw
        FROM ingestion.position_observation;

        CREATE VIEW read_model.graph_relation AS
        SELECT e.*, e.relationship_type AS public_type, false AS corroborates
        FROM read_model.graph_edge AS e WHERE read_model.ordinary_graph_edge_is_public(e);
    ELSE
        CREATE VIEW read_model.graph_position_time AS
        SELECT observation_id, temporal_conflict, effective_from_raw, effective_to_raw
        FROM ingestion.position_observation;

        CREATE VIEW read_model.graph_relation AS
        SELECT e.*, read_model.public_graph_relationship_type(e) AS public_type,
               EXISTS (SELECT FROM read_model.consolidated_graph_position AS pair
                       WHERE pair.supporting_edge_id = e.edge_id) AS corroborates
        FROM read_model.graph_edge AS e
        WHERE read_model.ordinary_graph_edge_is_public(e)
          AND CASE WHEN e.relationship_type = 'MANAGES' THEN NOT EXISTS (
              SELECT FROM read_model.corporate_mandate_graph_proof AS mandate
              WHERE (mandate.edge_id, mandate.claim_observation_id) = (e.edge_id, e.observation_id)
          ) ELSE true END;
    END IF;
END;
$migration$;

-- Resolve the aliases once per root. Only test whether a candidate
-- corroboration still holds if the traversal actually reaches its edge.
CREATE FUNCTION read_model.graph_incidence(root_id uuid, root_kind text, after_id bigint)
RETURNS TABLE(members uuid[], hidden bigint[], additional bigint[])
LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
DECLARE
    offices uuid[];
BEGIN
    members := ARRAY[root_id];
    hidden := '{}';
    additional := '{}';
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        IF root_kind = 'person' THEN
            members := members || ARRAY(SELECT read_model.public_graph_person_members(root_id));
        ELSE
            offices := members || ARRAY(SELECT read_model.equivalent_organization_members(root_id));
            members := offices || ARRAY(
                SELECT pair.organization_alias_id FROM read_model.consolidated_graph_position AS pair
                WHERE NOT pair.organization_position_only AND pair.organization_anchor_id = root_id
            );
            -- A corroborated office need not be a global organisation alias.
            additional := ARRAY(
                SELECT DISTINCT pair.primary_edge_id
                FROM read_model.current_dated_official_position_fact AS pair
                WHERE pair.organization_alias_id = ANY(offices) AND pair.organization_anchor_id <> ALL(members)
                  AND pair.primary_edge_id > after_id
            );
        END IF;

        hidden := ARRAY(
            SELECT pair.supporting_edge_id FROM read_model.consolidated_graph_position AS pair
            WHERE pair.supporting_edge_id > after_id AND NOT pair.organization_position_only
              AND CASE WHEN root_kind = 'person' THEN pair.canonical_id = root_id
                       ELSE pair.organization_anchor_id = root_id END
            UNION ALL
            SELECT pair.supporting_edge_id FROM knowledge.dated_official_position_fact AS pair
            WHERE pair.supporting_edge_id > after_id
              AND CASE WHEN root_kind = 'person'
                       THEN pair.canonical_id = ANY(members) AND pair.alias_id = ANY(members)
                       ELSE pair.organization_anchor_id = ANY(offices) OR pair.organization_alias_id = ANY(offices) END
        );
    END IF;
    IF root_kind = 'organization' AND EXISTS (
        SELECT FROM knowledge.identity_candidate AS link WHERE link.subject_id = root_id
          AND link.method = 'exact_legal_unit_siren' AND link.rule_version = 1 AND link.state = 'confirmed'
    ) THEN
        members := members || ARRAY(
            SELECT (array_agg(link.canonical_id))[1]
            FROM read_model.lobbying_legal_unit_identity_evidence AS link
            WHERE link.alias_id = root_id HAVING count(*) = 1
        );
    END IF;
    members := ARRAY(SELECT DISTINCT member FROM unnest(members) AS candidate(member));
    RETURN NEXT;
END;
$$;

-- Derived relations are not necessarily stored at their public endpoint.
-- Their keys and date bounds suffice until the page has been selected.
CREATE FUNCTION read_model.graph_related_edges(member_id uuid, outgoing boolean, after_id bigint, requested_type text)
RETURNS TABLE(edge_id bigint, from_id uuid, to_id uuid, relationship_type text, fact_kind text,
              observation_id bigint, effective_from date, effective_to date, effective_to_precision text, observed_on date)
LANGUAGE plpgsql STABLE STRICT ROWS 2 AS $$
DECLARE
    candidates bigint[];
BEGIN
    IF requested_type IN ('', 'REGISTERED_UNDER') AND EXISTS (
        SELECT FROM knowledge.organization_registration AS edge
        WHERE edge.edge_id > after_id AND (CASE WHEN outgoing THEN edge.organization_id ELSE edge.legal_unit_id END) = member_id
    ) THEN
        RETURN QUERY
        SELECT e.edge_id, e.organization_id, e.legal_unit_id, 'REGISTERED_UNDER'::text,
               'organization'::text, proof.id, NULL::date, NULL::date, NULL::text, proof.observed_on
        FROM read_model.organization_registration AS e
        JOIN ingestion.observation AS proof ON proof.id = e.organization_observation_id
        WHERE e.edge_id > after_id AND (CASE WHEN outgoing THEN e.organization_id ELSE e.legal_unit_id END) = member_id;
    END IF;
    IF to_regclass('read_model.declared_employment_graph_edge') IS NULL THEN
        RETURN;
    END IF;

    IF requested_type IN ('', 'DECLARES_LOBBYING_CLIENT') THEN
        RETURN QUERY
        SELECT e.edge_id, e.registrant_id, e.legal_unit_id, 'DECLARES_LOBBYING_CLIENT'::text,
               'lobbying_client'::text, proof.id, NULL::date, NULL::date, NULL::text, proof.observed_on
        FROM knowledge.lobbying_client_relation AS e
        JOIN ingestion.observation AS proof ON proof.id = e.client_observation_id
        WHERE e.edge_id > after_id AND (CASE WHEN outgoing THEN e.registrant_id ELSE e.legal_unit_id END) = member_id
          AND read_model.lobbying_client_relation_is_public(e);
    END IF;
    IF requested_type IN ('', 'DECLARED_EMPLOYED_BY') THEN
        -- A withdrawn alias can expose the original employer again.
        SELECT array_agg(role.observation_id) INTO candidates
        FROM read_model.projected_declared_parliamentary_employment AS role
        WHERE CASE WHEN outgoing THEN role.person_id = member_id
                   ELSE role.employer_person_id = member_id OR EXISTS (
                       SELECT FROM knowledge.identity_evidence AS actor
                       WHERE actor.observation_id = role.employer_observation_id AND actor.entity_id = member_id)
              END;

        IF candidates IS NOT NULL THEN
            RETURN QUERY
            SELECT e.edge_id, e.from_id, e.to_id, e.relationship_type, e.fact_kind, e.observation_id,
                   e.effective_from, e.effective_to, e.effective_to_precision, e.observed_on
            FROM read_model.declared_employment_graph_edge AS e
            JOIN ingestion.source AS current ON (current.key, current.revision) = (e.source, e.revision)
            WHERE e.observation_id = ANY(candidates) AND e.edge_id > after_id
              AND (CASE WHEN outgoing THEN e.from_id ELSE e.to_id END) = member_id;
        END IF;
    END IF;
    IF requested_type IN ('', 'MANAGES') THEN
        SELECT array_agg(edge.edge_id) INTO candidates
        FROM knowledge.corporate_mandate_organization AS binding
        JOIN read_model.graph_edge AS edge ON edge.observation_id = binding.position_observation_id
        WHERE (CASE WHEN outgoing THEN edge.from_id ELSE binding.legal_unit_id END) = member_id
          AND edge.fact_kind = 'position' AND edge.relationship_type = 'MANAGES' AND edge.edge_id > after_id;

        IF candidates IS NOT NULL THEN
            RETURN QUERY
            SELECT e.edge_id, e.from_id, e.to_id, e.relationship_type, e.fact_kind, e.observation_id,
                   e.effective_from, e.effective_to, e.effective_to_precision, e.observed_on
            FROM read_model.corporate_mandate_graph_edge AS e WHERE e.edge_id = ANY(candidates);
        END IF;
    END IF;
END;
$$;

-- These ids have already passed all visibility checks in this read-only
-- snapshot. In particular, do not resolve company identities a second time.
CREATE FUNCTION read_model.graph_descriptions(ids bigint[])
RETURNS TABLE(edge_id bigint, fact_kind text, observation_id bigint, title text, observed_on date,
              effective_from date, effective_to date, effective_from_precision text, effective_to_precision text)
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    found_count integer;
BEGIN
    RETURN QUERY
    SELECT e.edge_id, e.fact_kind, e.observation_id, e.title, e.observed_on, e.effective_from,
           e.effective_to, e.effective_from_precision, e.effective_to_precision
    FROM read_model.graph_edge AS e WHERE e.edge_id = ANY(ids);
    GET DIAGNOSTICS found_count = ROW_COUNT;
    IF found_count = cardinality(ids) THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT e.edge_id, 'organization'::text, o.id, NULL::text, o.observed_on,
           NULL::date, NULL::date, NULL::text, NULL::text
    FROM knowledge.organization_registration AS e
    JOIN ingestion.observation AS o ON o.id = e.organization_observation_id
    WHERE e.edge_id = ANY(ids);
    IF to_regclass('read_model.declared_employment_graph_edge') IS NULL THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT e.edge_id, 'lobbying_client'::text, o.id,
           CASE client.is_former WHEN true THEN 'Ancien client déclaré'
                WHEN false THEN NULL ELSE 'Statut du client non précisé' END,
           o.observed_on, NULL::date, NULL::date, NULL::text, NULL::text
    FROM knowledge.lobbying_client_relation AS e
    JOIN ingestion.lobbying_client_observation AS client ON client.observation_id = e.client_observation_id
    JOIN ingestion.observation AS o ON o.id = e.client_observation_id
    WHERE e.edge_id = ANY(ids);
    IF EXISTS (SELECT FROM knowledge.graph_edge_key AS k
               WHERE k.edge_id = ANY(ids) AND k.relationship_type = 'DECLARED_EMPLOYED_BY') THEN
        RETURN QUERY
        SELECT e.edge_id, e.fact_kind, e.observation_id, e.title, e.observed_on, e.effective_from,
               e.effective_to, e.effective_from_precision, e.effective_to_precision
        FROM read_model.declared_employment_graph_edge AS e WHERE e.edge_id = ANY(ids);
    END IF;
END;
$$;

-- The old traversal functions materialised full proof rows for every
-- incident candidate. The remaining graph views still serve individual proofs.
DROP FUNCTION IF EXISTS read_model.declared_graph_edges_at(uuid, boolean, bigint);
DROP FUNCTION IF EXISTS read_model.organization_legal_graph_edges_at(uuid, boolean, bigint, bigint[], text);
DROP FUNCTION IF EXISTS read_model.corporate_mandate_graph_edges_at(uuid, boolean, bigint, bigint[], text);
