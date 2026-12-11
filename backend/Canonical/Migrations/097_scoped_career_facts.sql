CREATE FUNCTION read_model.source_edition_is_current(source_key text, revision_key bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.source_projection AS published
        WHERE (published.source, published.revision) = (source_key, revision_key)
          AND published.revision = (
              SELECT batch.revision FROM ingestion.batch AS batch
              WHERE batch.source = source_key AND batch.publication_scope = ''
              ORDER BY batch.revision DESC LIMIT 1
          )
    );
$$;

CREATE OR REPLACE FUNCTION read_model.graph_edge_is_public(edge read_model.graph_edge) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT
AS $$
BEGIN
    IF (edge).relationship_type = 'EMPLOYED_BY' THEN
        RETURN (edge).assertion_kind = 'official_record' AND EXISTS (
            SELECT FROM (
                SELECT observation_id FROM ingestion.public_parliamentary_collaboration AS role
                WHERE role.observation_id = (edge).observation_id
                  AND (role.person_id, role.employer_person_id) = ((edge).from_id, (edge).to_id)
                  AND (role.source, role.revision, role.document_id) = ((edge).source, (edge).revision, (edge).document_id)
                LIMIT 1
            ) AS collaboration
        );
    END IF;

    -- The fact and endpoints have exact proofs in the same edition. Check the
    -- latest acceptance here so superseded editions disappear before projection.
    RETURN EXISTS (
        SELECT
        FROM ingestion.batch AS batch
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation AS proof
            WHERE (proof.id, proof.batch_id, proof.kind) = ((edge).observation_id, batch.id, (edge).fact_kind)
            LIMIT 1
        ) AS fact
        WHERE (batch.source, batch.revision, batch.document_id) = ((edge).source, (edge).revision, (edge).document_id)
          AND CASE WHEN batch.publication_scope <> '' THEN
              read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          ELSE read_model.source_edition_is_current(batch.source, batch.revision) END
          AND 2 = (
              SELECT count(*)
              FROM read_model.projected_identity AS identity
              CROSS JOIN LATERAL (
                  SELECT 1 FROM ingestion.public_observation AS proof
                  WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id) =
                      (identity.observation_id, batch.id, identity.kind, identity.external_id)
                  LIMIT 1
              ) AS visible
              WHERE identity.entity_id IN ((edge).from_id, (edge).to_id)
                AND (identity.source, identity.revision, identity.document_id) =
                    (batch.source, batch.revision, batch.document_id)
          )
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.search_identity_is_current(identity_id uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.projected_identity AS identity
        JOIN ingestion.observation AS observation ON observation.id = identity.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
        WHERE identity.entity_id = identity_id AND CASE
            WHEN batch.publication_scope <> '' THEN
                read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
            WHEN batch.source = 'jorf' THEN
                read_model.source_edition_is_current(batch.source,
                    (SELECT revision FROM knowledge.source_projection WHERE source = batch.source))
            ELSE read_model.source_edition_is_current(batch.source, batch.revision)
        END
    );
$$;

CREATE INDEX career_fact_source_revision_idx ON read_model.career_fact (source, revision);
DROP INDEX read_model.career_fact_source_idx;

-- Classify the documented role. A parliamentary collaboration in an opinion
-- can be a career fact even when the opinion does not name an employer.
CREATE FUNCTION read_model.career_facts_for_batch(batch_key uuid)
RETURNS SETOF read_model.career_fact LANGUAGE sql STABLE AS $$
    SELECT position.observation_id, position.person_id, position.organization_id,
           CASE WHEN position.source IN ('assemblee', 'assemblee-archives') THEN detail.organization_key
                ELSE position.organization_id::text END,
           position.external_id, position.source, position.revision, detail.position_kind, detail.normalized_title, proof.assertion_kind,
           CASE WHEN classification.institutional OR classification.collaboration
                     OR (position.source = 'hatvp' AND detail.position_kind = 'elected_mandate') THEN 'public'
                ELSE coalesce(organization.sector, 'unknown') END,
           classification.institutional,
           classification.institutional AND (
               detail.position_kind = 'ministerial_cabinet'
               OR lower(coalesce(organization.original_type, '')) IN ('cabinet ministériel', 'cabinet ministeriel')
               OR organization.normalized_name ~ '^cabinet (du premier ministre|du ministre |de la ministre |du secretaire d etat|de la secretaire d etat)'
           ),
           classification.collaboration,
           (position.source = 'lobbying' OR batch.publication_scope <> '') AND detail.position_kind = 'lobbying_representative'
               AND proof.assertion_kind = 'declaration',
           position.source = 'hatvp' AND detail.position_kind = 'management'
               AND proof.locator LIKE '%/participationDirigeantDto/items[%'
               AND detail.declared_retained IS DISTINCT FROM false,
           bounds.earliest_start, bounds.latest_end,
           coalesce(bounds.earliest_start::date, detail.effective_to,
               CASE WHEN detail.temporal_status = 'observed_current' THEN proof.observed_on END),
           coalesce(bounds.latest_end::date,
               CASE WHEN detail.temporal_status = 'observed_current'
                         AND (bounds.earliest_start IS NULL OR proof.observed_on >= bounds.earliest_start::date)
                    THEN proof.observed_on END,
               bounds.latest_start::date)
    FROM ingestion.batch AS batch
    JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
        AND proof.kind = 'position' AND proof.visibility = 'public'
    JOIN ingestion.position_observation AS detail ON detail.observation_id = proof.id
    JOIN read_model.projected_position AS position ON position.observation_id = proof.id
        AND (position.source, position.revision, position.document_id) = (batch.source, batch.revision, batch.document_id)
    LEFT JOIN ingestion.organization_observation AS organization
        ON (organization.batch_id, organization.source_entity_id) = (detail.batch_id, detail.organization_key)
    CROSS JOIN LATERAL (
        SELECT proof.assertion_kind = 'official_record' AND position.organization_id IS NOT NULL
                   AND organization.sector IS NOT DISTINCT FROM 'public'
                   AND ((position.source = 'dila' AND detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
                         AND organization.organization_kind = 'administrative_service')
                        OR (position.source IN ('assemblee', 'assemblee-archives', 'senat')
                            AND detail.position_kind = 'parliamentary_mandate')
                        OR position.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
                        OR (batch.publication_scope <> '' AND detail.position_kind IN (
                            'administrative_assignment', 'ministerial_cabinet', 'parliamentary_mandate',
                            'public_mandate', 'elected_mandate'))) AS institutional,
               (position.source = 'assemblee' OR (batch.publication_scope <> '' AND organization.sector IS NOT DISTINCT FROM 'public'))
                   AND detail.position_kind = 'parliamentary_collaboration'
                   AND proof.assertion_kind = 'official_record' AS collaboration
    ) AS classification
    CROSS JOIN LATERAL (
        SELECT read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, false) AS earliest_start,
               read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, true) AS latest_start,
               read_model.career_date_boundary(detail.effective_to, detail.effective_to_precision,
                   detail.effective_to_raw, true) AS latest_end
    ) AS bounds
    WHERE batch.id = batch_key AND NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
      AND (bounds.earliest_start IS NULL OR bounds.latest_end IS NULL OR bounds.earliest_start <= bounds.latest_end);
$$;

CREATE OR REPLACE FUNCTION read_model.refresh_career_facts(source text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM FROM ingestion.source WHERE key = $1 FOR NO KEY UPDATE;

    DELETE FROM read_model.career_fact AS fact
    USING ingestion.batch AS batch
    WHERE (fact.source, fact.revision) = (batch.source, batch.revision)
      AND fact.source = $1 AND batch.publication_scope = '';

    INSERT INTO read_model.career_fact
    SELECT fact.*
    FROM knowledge.source_projection AS projection
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
    CROSS JOIN LATERAL read_model.career_facts_for_batch(batch.id) AS fact
    WHERE projection.source = $1 AND batch.publication_scope = '';
END;
$$;

CREATE FUNCTION read_model.refresh_scoped_career_facts(source_key text, revision bigint, previous_revision bigint)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    scoped_batch ingestion.batch%ROWTYPE;
BEGIN
    PERFORM FROM ingestion.source WHERE key = source_key FOR NO KEY UPDATE;

    SELECT batch.* INTO scoped_batch
    FROM ingestion.batch AS batch
    JOIN knowledge.scope_projection AS projection ON (projection.source, projection.scope, projection.revision) =
        (batch.source, batch.publication_scope, batch.revision)
    WHERE (batch.source, batch.revision) = (source_key, refresh_scoped_career_facts.revision)
      AND batch.publication_scope <> '';
    IF NOT FOUND THEN
        RETURN;
    END IF;

    DELETE FROM read_model.career_fact AS fact
    USING ingestion.batch AS batch
    WHERE (fact.source, fact.revision) = (batch.source, batch.revision)
      AND (batch.source, batch.publication_scope) = (scoped_batch.source, scoped_batch.publication_scope)
      AND batch.revision IN (previous_revision, scoped_batch.revision);

    IF read_model.graph_scope_is_current(scoped_batch.source, scoped_batch.publication_scope, scoped_batch.revision) THEN
        INSERT INTO read_model.career_fact
        SELECT * FROM read_model.career_facts_for_batch(scoped_batch.id);
    END IF;
END;
$$;

CREATE FUNCTION read_model.career_edition_is_current(source_key text, revision_key bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.batch AS batch
        WHERE (batch.source, batch.revision) = (source_key, revision_key)
          AND CASE WHEN batch.publication_scope <> '' THEN
              read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          ELSE read_model.source_edition_is_current(batch.source, batch.revision) END
    );
$$;

CREATE OR REPLACE FUNCTION read_model.career_position_is_public(position_id bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    visible boolean;
BEGIN
    SELECT read_model.graph_edge_is_public(edge) INTO visible
    FROM read_model.graph_edge AS edge WHERE edge.observation_id = position_id AND edge.fact_kind = 'position'
    LIMIT 1;

    IF FOUND THEN
        RETURN visible;
    END IF;

    -- Some documented positions have no graph edge. Scoped proofs must also
    -- belong to the currently accepted edition, including the named parties.
    RETURN EXISTS (
        SELECT FROM read_model.position AS position
        JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        WHERE position.observation_id = position_id
          AND CASE WHEN batch.publication_scope <> '' THEN
              read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
              AND EXISTS (
                  SELECT FROM ingestion.person_observation AS person
                  JOIN ingestion.public_observation AS proof ON proof.id = person.observation_id
                  WHERE (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
              )
              AND (position.organization_id IS NULL OR EXISTS (
                  SELECT FROM ingestion.organization_observation AS organization
                  JOIN ingestion.public_observation AS proof ON proof.id = organization.observation_id
                  WHERE (organization.batch_id, organization.source_entity_id) = (detail.batch_id, detail.organization_key)
              ))
          ELSE true END
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.career_identity_is_current(identity_id uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.projected_identity AS identity
        WHERE identity.entity_id = identity_id AND identity.kind = 'person'
          AND read_model.search_identity_is_current(identity.entity_id)
    );
$$;

CREATE OR REPLACE VIEW read_model.career_position_sector AS
SELECT fact.observation_id,
       CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
            ELSE fact.documented_sector END AS sector
FROM read_model.career_fact AS fact
LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
    AS verified ON true
WHERE read_model.career_edition_is_current(fact.source, fact.revision)
  AND read_model.career_position_is_public(fact.observation_id);

CREATE OR REPLACE FUNCTION read_model.career_pair(anchor_id uuid, mode text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date)
RETURNS bigint[] LANGUAGE plpgsql STABLE AS $$
DECLARE
    members uuid[];
    matched_positions bigint[];
BEGIN
    IF NOT read_model.career_identity_is_current(anchor_id) THEN
        RETURN NULL;
    END IF;

    -- Only known exact links can affect grouping. Most source identities have no aliases.
    IF EXISTS (SELECT FROM knowledge.assemblee_identity_link AS link WHERE anchor_id IN (link.canonical_id, link.alias_id))
       OR EXISTS (SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = anchor_id AND link.state = 'confirmed')
       OR EXISTS (
           SELECT FROM knowledge.lobbying_documented_identity_link AS link
           WHERE link.canonical_id = anchor_id OR link.alias_id = anchor_id
       )
    THEN
        IF NOT EXISTS (SELECT FROM read_model.resolve_graph_node(anchor_id) AS resolved WHERE resolved.entity_id = anchor_id) THEN
            RETURN NULL;
        END IF;
        SELECT array_agg(member) INTO members
        FROM read_model.graph_members(anchor_id) AS member
        WHERE read_model.career_identity_is_current(member);
    ELSE
        members := ARRAY[anchor_id];
    END IF;

    IF mode = 'cabinet-to-lobbying' THEN
        SELECT ARRAY[link.former_position_observation_id, link.publisher_position_observation_id, link.registry_position_observation_id]
        INTO matched_positions
        FROM read_model.lobbying_documented_identity_proof AS link
        JOIN read_model.identity_link AS visible ON (visible.canonical_id, visible.alias_id) = (link.canonical_id, link.alias_id)
            AND visible.method = 'lobbying_documented_cabinet'
        WHERE link.canonical_id = anchor_id AND link.cabinet_decision_observation_id IS NOT NULL
          AND link.alias_id = ANY(members)
          AND EXISTS (
              SELECT FROM read_model.career_fact AS fact
              WHERE fact.observation_id IN (link.former_position_observation_id,
                    link.publisher_position_observation_id, link.registry_position_observation_id)
                AND (source_key IS NULL OR fact.source = source_key)
                AND (role_kind IS NULL OR fact.position_kind = role_kind)
                AND (sector_key IS NULL OR fact.documented_sector = sector_key)
                AND (proof_kind IS NULL OR fact.assertion_kind = proof_kind)
                AND (target_org IS NULL OR fact.organization_id = target_org OR (
                    fact.observation_id IN (link.publisher_position_observation_id, link.registry_position_observation_id) AND EXISTS (
                        SELECT FROM read_model.legal_unit AS unit
                        WHERE unit.siren = link.siren AND unit.entity_id = target_org
                    )
                ))
                AND (from_date IS NULL OR fact.window_end >= from_date)
                AND (to_date IS NULL OR fact.window_start <= to_date)
          )
        ORDER BY link.cabinet_decision_observation_id, link.registry_position_observation_id
        LIMIT 1;

        IF matched_positions IS NOT NULL THEN
            RETURN matched_positions;
        END IF;
    END IF;

    WITH roles AS MATERIALIZED (
        SELECT fact.*,
               CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
                    ELSE fact.documented_sector END AS sector,
               (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                    SELECT FROM read_model.legal_unit AS unit
                    WHERE unit.siren = verified.siren AND unit.entity_id = target_org LIMIT 1
               )) AS organization_matches
        FROM read_model.career_fact AS fact
        LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
            AS verified ON true
        WHERE fact.person_id = ANY(members)
          AND read_model.career_edition_is_current(fact.source, fact.revision)
          AND read_model.career_position_is_public(fact.observation_id)
          AND CASE WHEN fact.source IN ('documented-transitions', 'lobbying')
              THEN NOT read_model.is_redundant_documented_position(anchor_id, fact.person_id, fact.observation_id)
              ELSE true END
          AND CASE mode
              WHEN 'institutional' THEN fact.institutional
              WHEN 'cabinet-to-lobbying' THEN fact.cabinet OR fact.lobbying
              WHEN 'collaboration-to-lobbying' THEN fact.collaboration OR fact.lobbying
              ELSE fact.documented_sector IN ('public', 'private') OR fact.bodacc_candidate
          END
    ), filtered AS MATERIALIZED (
        SELECT roles.*, organization_matches
            AND (source_key IS NULL OR roles.source = source_key)
            AND (role_kind IS NULL OR roles.position_kind = role_kind)
            AND (sector_key IS NULL OR roles.sector = sector_key)
            AND (proof_kind IS NULL OR roles.assertion_kind = proof_kind)
            AND (from_date IS NULL OR roles.window_end >= from_date)
            AND (to_date IS NULL OR roles.window_start <= to_date) AS matches_filters
        FROM roles
    )
    SELECT ARRAY[first.observation_id, second.observation_id] INTO matched_positions
    FROM filtered AS first
    JOIN filtered AS second ON first.observation_id <> second.observation_id
    WHERE CASE mode
        WHEN 'institutional' THEN first.matches_filters AND second.matches_filters
            AND first.observation_id < second.observation_id
            AND (first.position_key <> second.position_key OR first.institution_key <> second.institution_key)
            AND (first.institution_key, first.normalized_title) <> (second.institution_key, second.normalized_title)
        WHEN 'mixed' THEN first.sector = 'public' AND second.sector = 'private'
        WHEN 'public-to-private' THEN first.sector = 'public' AND second.sector = 'private' AND first.latest_end < second.earliest_start
        WHEN 'private-to-public' THEN first.sector = 'private' AND second.sector = 'public' AND first.latest_end < second.earliest_start
        WHEN 'cabinet-to-lobbying' THEN first.cabinet AND second.lobbying AND first.latest_end < second.earliest_start
        WHEN 'collaboration-to-lobbying' THEN first.collaboration AND second.lobbying AND first.latest_end < second.earliest_start
    END AND (first.matches_filters OR second.matches_filters)
    ORDER BY first.observation_id, second.observation_id LIMIT 1;

    RETURN matched_positions;
END;
$$;

SELECT read_model.refresh_scoped_career_facts(batch.source, batch.revision, 0)
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS published USING (source, scope, revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision, batch.publication_scope) =
    (published.source, published.revision, published.scope)
WHERE EXISTS (
    SELECT FROM ingestion.observation AS observation
    WHERE observation.batch_id = batch.id AND observation.kind = 'position'
)
ORDER BY batch.source, batch.revision;
