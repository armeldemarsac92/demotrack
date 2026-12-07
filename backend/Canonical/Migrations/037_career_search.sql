CREATE TABLE read_model.career_fact (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation (observation_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_id uuid REFERENCES knowledge.identity (id),
    institution_key text,
    position_key text NOT NULL,
    source text NOT NULL,
    revision bigint NOT NULL,
    position_kind text NOT NULL,
    normalized_title text NOT NULL,
    assertion_kind text NOT NULL,
    documented_sector text NOT NULL,
    institutional boolean NOT NULL,
    cabinet boolean NOT NULL,
    collaboration boolean NOT NULL,
    lobbying boolean NOT NULL,
    bodacc_candidate boolean NOT NULL,
    earliest_start timestamp,
    latest_end timestamp,
    window_start date,
    window_end date,
    FOREIGN KEY (source, revision) REFERENCES ingestion.batch (source, revision)
);

CREATE INDEX career_fact_source_idx ON read_model.career_fact (source);
CREATE INDEX career_fact_person_idx ON read_model.career_fact (person_id, observation_id);
CREATE INDEX career_fact_private_candidate_idx ON read_model.career_fact (person_id)
    WHERE documented_sector = 'private' OR bodacc_candidate;
CREATE INDEX career_fact_institutional_idx ON read_model.career_fact (person_id) WHERE institutional;
CREATE INDEX career_fact_lobbying_start_idx ON read_model.career_fact (person_id)
    WHERE lobbying AND earliest_start IS NOT NULL;

CREATE FUNCTION read_model.career_date_boundary(day date, date_precision text, raw_value text, upper_bound boolean)
RETURNS timestamp LANGUAGE sql IMMUTABLE AS $$
    SELECT CASE
        WHEN day IS NULL THEN NULL
        WHEN date_precision = 'second' AND right(raw_value, 8) ~ '^([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]$'
            THEN day + right(raw_value, 8)::time
        WHEN NOT upper_bound THEN day::timestamp
        ELSE CASE date_precision
            WHEN 'year' THEN date_trunc('year', day::timestamp) + interval '1 year'
            WHEN 'month' THEN date_trunc('month', day::timestamp) + interval '1 month'
            ELSE day::timestamp + interval '1 day'
        END - interval '1 microsecond'
    END;
$$;

CREATE FUNCTION read_model.refresh_career_facts(source text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM FROM ingestion.source WHERE key = $1 FOR NO KEY UPDATE;
    DELETE FROM read_model.career_fact AS fact WHERE fact.source = $1;

    INSERT INTO read_model.career_fact (
        observation_id, person_id, organization_id, institution_key, position_key, source, revision, position_kind,
        normalized_title, assertion_kind, documented_sector, institutional, cabinet, collaboration, lobbying,
        bodacc_candidate, earliest_start, latest_end, window_start, window_end
    )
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
           position.source = 'lobbying' AND detail.position_kind = 'lobbying_representative'
               AND proof.assertion_kind = 'declaration',
           position.source = 'hatvp' AND detail.position_kind = 'management'
               AND proof.locator LIKE '%/participationDirigeantDto/items[%'
               AND detail.declared_retained IS DISTINCT FROM false,
           bounds.earliest_start, bounds.latest_end,
           coalesce(bounds.earliest_start::date, detail.effective_to, proof.observed_on),
           coalesce(bounds.latest_end::date,
               CASE WHEN detail.temporal_status = 'observed_current'
                         AND proof.observed_on >= bounds.earliest_start::date THEN proof.observed_on END,
               bounds.latest_start::date, proof.observed_on)
    FROM read_model.projected_position AS position
    JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (position.source, position.revision)
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    JOIN ingestion.observation AS proof ON proof.id = position.observation_id AND proof.visibility = 'public'
    LEFT JOIN ingestion.organization_observation AS organization
        ON (organization.batch_id, organization.source_entity_id) = (detail.batch_id, detail.organization_key)
    CROSS JOIN LATERAL (
        SELECT proof.assertion_kind = 'official_record' AND position.organization_id IS NOT NULL
                   AND organization.sector IS NOT DISTINCT FROM 'public'
                   AND ((position.source = 'dila' AND detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
                         AND organization.organization_kind = 'administrative_service')
                        OR (position.source IN ('assemblee', 'assemblee-archives', 'senat')
                            AND detail.position_kind = 'parliamentary_mandate')) AS institutional,
               position.source = 'assemblee' AND detail.position_kind = 'parliamentary_collaboration'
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
    WHERE position.source = $1 AND NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
      AND (bounds.earliest_start IS NULL OR bounds.latest_end IS NULL OR bounds.earliest_start <= bounds.latest_end);
END;
$$;

SELECT read_model.refresh_career_facts(source)
FROM (SELECT DISTINCT source FROM read_model.projected_position) AS sources ORDER BY source;

-- The registry links a specific mandate to a SIREN, not all similarly named
-- organizations. Historical sector requires evidence from both notices.
CREATE FUNCTION read_model.career_bodacc_identity(position_id bigint)
RETURNS TABLE (siren text, private_sector boolean) LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
BEGIN
    RETURN QUERY
    SELECT mandate.siren,
           2 = (SELECT count(*) FROM ingestion.bodacc_mandate_notice AS notice
                WHERE notice.batch_id = mandate.batch_id
                  AND (lower(notice.verified_facts::jsonb ->> 'legalForm') ~ '^société d[''’]exercice libéral( |$)'
                       OR lower(notice.verified_facts::jsonb ->> 'legalForm') ~ '^société coopérative (ouvrière|et participative) '))
    FROM read_model.bodacc_mandate AS mandate
    WHERE mandate.position_observation_id = position_id
    LIMIT 1;
END;
$$;

CREATE FUNCTION read_model.career_position_is_public(position_id bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    RETURN EXISTS (SELECT FROM read_model.position AS position WHERE position.observation_id = position_id LIMIT 1);
END;
$$;

CREATE VIEW read_model.career_position_sector AS
SELECT fact.observation_id,
       CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
            ELSE fact.documented_sector END AS sector
FROM read_model.career_fact AS fact
JOIN ingestion.source AS active ON (active.key, active.revision) = (fact.source, fact.revision)
LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
    AS verified ON true
WHERE read_model.career_position_is_public(fact.observation_id);

CREATE FUNCTION read_model.career_identity_is_current(identity_id uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.projected_identity AS identity
        JOIN ingestion.source AS active ON active.key = identity.source
        JOIN knowledge.source_projection AS projected
            ON (projected.source, projected.revision) = (active.key, active.revision)
        WHERE identity.entity_id = identity_id AND identity.kind = 'person'
          AND (identity.source = 'jorf' OR identity.revision = active.revision)
    );
$$;

CREATE FUNCTION read_model.career_pair(anchor_id uuid, mode text, source_key text, role_kind text, sector_key text,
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

    WITH roles AS MATERIALIZED (
        SELECT fact.*,
               CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
                    ELSE fact.documented_sector END AS sector,
               (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                    SELECT FROM read_model.legal_unit AS unit
                    WHERE unit.siren = verified.siren AND unit.entity_id = target_org LIMIT 1
               )) AS organization_matches
        FROM read_model.career_fact AS fact
        JOIN ingestion.source AS active ON (active.key, active.revision) = (fact.source, fact.revision)
        LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
            AS verified ON true
        WHERE fact.person_id = ANY(members) AND read_model.career_position_is_public(fact.observation_id)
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

CREATE FUNCTION read_model.search_careers(mode text, name_terms text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date, after_id uuid, page_size integer)
RETURNS TABLE (person_id uuid, position_ids bigint[])
LANGUAGE plpgsql STABLE ROWS 1001 AS $$
BEGIN
    IF mode IS NULL OR mode NOT IN ('mixed', 'public-to-private', 'private-to-public', 'institutional',
                                    'cabinet-to-lobbying', 'collaboration-to-lobbying') OR from_date > to_date THEN
        RETURN;
    END IF;

    RETURN QUERY
    WITH seeds AS (
        SELECT candidate.person_id AS id
        FROM read_model.career_fact AS candidate
        WHERE name_terms IS NULL AND (after_id IS NULL OR candidate.person_id > after_id)
          AND ((mode = 'institutional' AND candidate.institutional)
               OR (mode IN ('mixed', 'public-to-private', 'private-to-public')
                   AND (candidate.documented_sector = 'private' OR candidate.bodacc_candidate))
               OR (mode IN ('cabinet-to-lobbying', 'collaboration-to-lobbying')
                   AND candidate.lobbying AND candidate.earliest_start IS NOT NULL))
        GROUP BY candidate.person_id
        HAVING mode <> 'institutional' OR count(*) > 1
        UNION
        -- Assembly archives are the only exact aliases with projected positions.
        -- An anchor can have one responsibility in each of the two editions.
        SELECT link.canonical_id FROM knowledge.assemblee_identity_link AS link
        WHERE name_terms IS NULL AND mode = 'institutional' AND (after_id IS NULL OR link.canonical_id > after_id)
        UNION
        SELECT resolved.entity_id
        FROM read_model.projected_identity AS name
        CROSS JOIN LATERAL read_model.resolve_graph_node(name.entity_id) AS resolved
        WHERE name_terms IS NOT NULL AND name.kind = 'person' AND read_model.career_identity_is_current(name.entity_id)
          AND to_tsvector('simple'::regconfig, name.normalized_name) @@ to_tsquery('simple'::regconfig, name_terms)
          AND (after_id IS NULL OR resolved.entity_id > after_id)
    )
    SELECT seed.id, pair.positions
    FROM seeds AS seed
    CROSS JOIN LATERAL (
        SELECT read_model.career_pair(seed.id, mode, source_key, role_kind, sector_key, proof_kind, target_org, from_date, to_date)
            AS positions OFFSET 0
    ) AS pair
    WHERE pair.positions IS NOT NULL
    ORDER BY seed.id LIMIT greatest(0, least(coalesce(page_size, 50), 1001));
END;
$$;
