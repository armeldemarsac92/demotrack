SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE FUNCTION read_model.visible_identity_links_for_pair(
    canonical uuid, alias uuid, independent_only boolean, ignored_methods text[])
RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    proof_view regclass;
BEGIN
    IF read_model.identity_link_excluded(canonical, alias) THEN
        RETURN;
    END IF;

    FOR proof_view IN
        SELECT DISTINCT CASE WHEN independent_only
                       THEN coalesce(adapter.independent_proof_view, adapter.proof_view)
                       ELSE adapter.proof_view END
        FROM knowledge.identity_publication_link AS projected
        JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
        WHERE (projected.canonical_id, projected.alias_id) = (canonical, alias)
          AND adapter.proof_view IS NOT NULL AND projected.method <> ALL(ignored_methods)
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT * FROM %s AS proof WHERE (proof.canonical_id, proof.alias_id) = ($1, $2) AND proof.method <> ALL($3)', proof_view
        ) USING canonical, alias, ignored_methods;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid, independent_only boolean)
RETURNS SETOF read_model.visible_identity_link LANGUAGE sql STABLE STRICT AS $$
    SELECT * FROM read_model.visible_identity_links_for_pair(canonical, alias, independent_only, '{}');
$$;

-- Fact matching can use a verified direct link in either direction. A
-- link inferred from these mandates cannot serve as independent support.
CREATE FUNCTION read_model.dated_position_has_independent_identity(first_person uuid, second_person uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM (VALUES (first_person, second_person), (second_person, first_person)) AS members(anchor_id, alias_id)
        WHERE EXISTS (
            SELECT FROM read_model.visible_identity_links_for_pair(
                members.anchor_id, members.alias_id, true, ARRAY['official_position_affiliation'])
        ) AND read_model.identity_link_allows_publication(members.anchor_id, members.alias_id)
    );
$$;

-- A mandate is evidence about its term even when its person name is not usable for matching identities.
CREATE VIEW knowledge.dated_position_input AS
SELECT projected.observation_id, projected.person_id, projected.source, projected.revision,
       role.affiliation_identity_role, role.normalized_title, role.effective_from AS mandate_start,
       person.observation_id AS person_observation_id, organization.observation_id AS organization_observation_id,
       institution.identifier AS institution_key, document.sha256 AS document_sha256
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS role ON role.observation_id = projected.observation_id
JOIN ingestion.batch AS batch ON batch.id = role.batch_id
JOIN ingestion.observation AS observed ON observed.id = role.observation_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
JOIN ingestion.organization_observation AS organization
    ON (organization.batch_id, organization.source_entity_id) = (role.batch_id, role.organization_key)
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = role.observation_id
JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
CROSS JOIN LATERAL (
    SELECT min(identifier) AS identifier FROM unnest(organization.registry_identifiers) AS key(identifier)
    WHERE organization.organization_kind = 'regional_council' AND identifier ~ '^insee:region:[0-9]{2}$'
    HAVING count(DISTINCT identifier) = 1
) AS institution
WHERE role.position_kind = 'elected_mandate' AND role.affiliation_identity_role IS NOT NULL
  AND role.effective_from_precision = 'day' AND role.effective_from IS NOT NULL AND role.normalized_title <> ''
  AND observed.assertion_kind = 'official_record' AND observed.observed_on IS NOT NULL;

CREATE FUNCTION knowledge.public_dated_position_by_id(position_id bigint)
RETURNS SETOF knowledge.dated_position_input LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    SELECT input.* FROM knowledge.dated_position_input AS input
    WHERE input.observation_id = position_id AND read_model.career_edition_is_current(input.source, input.revision)
      AND NOT EXISTS (
          SELECT FROM unnest(ARRAY[input.observation_id, input.person_observation_id, input.organization_observation_id]) AS proof(id)
          WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id))
             OR EXISTS (
                 SELECT FROM ingestion.observation_document AS linked
                 JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                 WHERE linked.observation_id = proof.id
             )
      );
$$;

CREATE FUNCTION knowledge.independent_dated_position_pair(
    primary_observation bigint, supporting_observation bigint, canonical uuid, alias uuid)
RETURNS SETOF knowledge.dated_official_position_fact LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    SELECT primary_observation, supporting_observation, lead.edge_id, support.edge_id,
           canonical, alias, lead.to_id, support.to_id
    FROM knowledge.public_dated_position_by_id(primary_observation) AS reference
    CROSS JOIN knowledge.public_dated_position_by_id(supporting_observation) AS mention
    JOIN ingestion.position_observation AS term ON term.observation_id = supporting_observation
    JOIN ingestion.position_observation AS official ON official.observation_id = primary_observation
    JOIN read_model.graph_edge AS lead ON lead.observation_id = primary_observation AND lead.fact_kind = 'position'
    JOIN read_model.graph_edge AS support ON support.observation_id = supporting_observation AND support.fact_kind = 'position'
    WHERE (reference.person_id, mention.person_id) = (canonical, alias)
      AND (reference.affiliation_identity_role, mention.affiliation_identity_role) = ('reference', 'mention')
      AND (reference.institution_key, reference.mandate_start, reference.normalized_title) =
          (mention.institution_key, mention.mandate_start, mention.normalized_title)
      AND reference.source <> mention.source AND reference.document_sha256 <> mention.document_sha256
      AND NOT read_model.identity_link_excluded(canonical, alias)
      AND NOT official.temporal_conflict AND NOT term.temporal_conflict
      AND (official.temporal_status = term.temporal_status OR (official.temporal_status, term.temporal_status) IN (
          ('observed_current', 'unknown'), ('unknown', 'observed_current')
      ))
      AND (official.effective_to, official.effective_to_precision) IS NOT DISTINCT FROM
          (term.effective_to, term.effective_to_precision)
      AND official.effective_to_precision IS DISTINCT FROM 'second'
      AND (lead.from_id, support.from_id, lead.relationship_type) = (canonical, alias, support.relationship_type);
$$;

CREATE FUNCTION knowledge.dated_position_pairs_for_identity(first_person uuid, second_person uuid)
RETURNS SETOF knowledge.dated_official_position_fact LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN QUERY
    WITH directions(canonical, alias) AS (
        VALUES (first_person, second_person), (second_person, first_person)
    )
    SELECT pair.* FROM directions
    JOIN knowledge.identity_candidate AS decision ON (decision.claimant_id, decision.subject_id) = (directions.canonical, directions.alias)
    JOIN ingestion.position_observation AS term ON term.observation_id = decision.claim_observation_id
    CROSS JOIN LATERAL knowledge.dated_official_position_pair(
        decision.claim_observation_id, decision.decision_observation_id, directions.canonical, directions.alias) AS pair
    WHERE (decision.method, decision.rule_version, decision.state) = ('official_position_affiliation', 1, 'confirmed')
      AND term.position_kind = 'elected_mandate';

    IF NOT read_model.dated_position_has_independent_identity(first_person, second_person) THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT pair.* FROM (VALUES (first_person, second_person), (second_person, first_person)) AS members(canonical, alias)
    JOIN knowledge.dated_position_input AS reference ON reference.person_id = members.canonical
         AND reference.affiliation_identity_role = 'reference'
    JOIN knowledge.dated_position_input AS mention ON mention.person_id = members.alias
         AND mention.affiliation_identity_role = 'mention'
         AND (mention.institution_key, mention.mandate_start, mention.normalized_title) =
             (reference.institution_key, reference.mandate_start, reference.normalized_title)
    CROSS JOIN LATERAL knowledge.independent_dated_position_pair(
        reference.observation_id, mention.observation_id, members.canonical, members.alias) AS pair;
END;
$$;

CREATE TABLE knowledge.dated_position_recheck (
    first_person uuid NOT NULL REFERENCES knowledge.identity (id),
    second_person uuid NOT NULL REFERENCES knowledge.identity (id),
    PRIMARY KEY (first_person, second_person),
    CHECK (first_person < second_person)
);

CREATE FUNCTION knowledge.queue_dated_positions_for_people(people uuid[])
RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH RECURSIVE affected(id) AS (
        SELECT unnest(people)
        UNION
        SELECT adjacent.id FROM affected
        CROSS JOIN LATERAL (
            SELECT alias_id AS id FROM knowledge.identity_publication_link WHERE canonical_id = affected.id
            UNION
            SELECT canonical_id FROM knowledge.identity_publication_link WHERE alias_id = affected.id
        ) AS adjacent
    ), pairs AS (
        SELECT LEAST(link.canonical_id, link.alias_id) AS first_person, GREATEST(link.canonical_id, link.alias_id) AS second_person
        FROM affected JOIN knowledge.identity_publication_link AS link ON link.alias_id = affected.id
        WHERE NOT EXISTS (
            SELECT FROM (VALUES (link.canonical_id), (link.alias_id)) AS endpoint(id)
            WHERE NOT EXISTS (
                SELECT FROM read_model.projected_position AS projected
                JOIN ingestion.position_observation AS position ON position.observation_id = projected.observation_id
                WHERE projected.person_id = endpoint.id AND position.position_kind = 'elected_mandate'
                  AND position.affiliation_identity_role IS NOT NULL
            )
        )
        UNION
        SELECT LEAST(saved.canonical_id, saved.alias_id), GREATEST(saved.canonical_id, saved.alias_id)
        FROM affected JOIN knowledge.dated_official_position_fact AS saved ON saved.canonical_id = affected.id
        UNION
        SELECT LEAST(saved.canonical_id, saved.alias_id), GREATEST(saved.canonical_id, saved.alias_id)
        FROM affected JOIN knowledge.dated_official_position_fact AS saved ON saved.alias_id = affected.id
    )
    INSERT INTO knowledge.dated_position_recheck (first_person, second_person)
    SELECT first_person, second_person FROM pairs WHERE first_person <> second_person
    ORDER BY first_person, second_person ON CONFLICT DO NOTHING;
$$;

CREATE FUNCTION knowledge.queue_dated_positions_after_links() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT canonical_id FROM changed_identity_links UNION SELECT alias_id FROM changed_identity_links
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_dated_positions_after_link_insert
AFTER INSERT ON knowledge.identity_publication_link REFERENCING NEW TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_dated_positions_after_links();

CREATE TRIGGER queue_dated_positions_after_link_delete
AFTER DELETE ON knowledge.identity_publication_link REFERENCING OLD TABLE AS changed_identity_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_dated_positions_after_links();

CREATE FUNCTION knowledge.queue_dated_positions_after_identity_decisions() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT DISTINCT member.id FROM written_identity_decisions AS transition
        JOIN knowledge.identity_candidate AS candidate
            USING (method, rule_version, claim_observation_id, decision_observation_id)
        CROSS JOIN LATERAL (VALUES (candidate.claimant_id), (candidate.subject_id)) AS member(id)
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_dated_positions_after_identity_decisions
AFTER INSERT ON knowledge.identity_resolution_transition REFERENCING NEW TABLE AS written_identity_decisions
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_dated_positions_after_identity_decisions();

-- Keep the fact write in the original affiliation transaction during a worker upgrade.
CREATE OR REPLACE FUNCTION knowledge.project_dated_official_position_fact() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    supported boolean;
BEGIN
    IF TG_OP <> 'DELETE' AND (NEW.method, NEW.rule_version, NEW.state) =
        ('official_position_affiliation', 1, 'confirmed') THEN
        IF EXISTS (
            SELECT FROM ingestion.position_observation AS term
            WHERE term.observation_id = NEW.claim_observation_id AND term.position_kind = 'elected_mandate'
        ) THEN
            WITH exact_pair AS MATERIALIZED (
                SELECT * FROM knowledge.dated_official_position_pair(
                    NEW.claim_observation_id, NEW.decision_observation_id, NEW.claimant_id, NEW.subject_id)
            ), saved AS (
                INSERT INTO knowledge.dated_official_position_fact
                SELECT * FROM exact_pair
                ON CONFLICT (primary_observation_id, supporting_observation_id) DO NOTHING
            )
            SELECT EXISTS (SELECT FROM exact_pair) INTO supported;
            IF supported THEN
                RETURN NULL;
            END IF;
        END IF;
    END IF;
    IF TG_OP <> 'INSERT' AND (OLD.method, OLD.rule_version, OLD.state) =
        ('official_position_affiliation', 1, 'confirmed') THEN
        DELETE FROM knowledge.dated_official_position_fact
        WHERE (primary_observation_id, supporting_observation_id) =
            (OLD.claim_observation_id, OLD.decision_observation_id)
          AND NOT read_model.dated_position_has_independent_identity(OLD.claimant_id, OLD.subject_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION knowledge.dated_position_edition_people(source_key text, revision_keys bigint[]) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT DISTINCT person.id
    FROM ingestion.batch AS batch
    JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
    JOIN knowledge.identity AS person ON (person.source, person.kind, person.source_entity_id) = (batch.source, 'person', role.person_key)
    WHERE batch.source = source_key AND batch.revision = ANY(revision_keys)
      AND role.position_kind = 'elected_mandate' AND role.affiliation_identity_role IS NOT NULL;
$$;

CREATE FUNCTION knowledge.dated_position_withdrawal_people(source_key text, scope_key text, record_key text) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    WITH documents AS MATERIALIZED (
        SELECT document.id FROM ingestion.withdrawal_lookup_keys(source_key, scope_key, record_key) AS requested
        JOIN ingestion.document AS document ON document.source = source_key AND requested.external_id = ANY(
           ingestion.document_withdrawal_keys(document.source, document.external_id, document.version, document.sha256))
        WHERE requested.scope = 'document'
    ), affected AS MATERIALIZED (
        SELECT * FROM ingestion.observations_affected_by_withdrawal(source_key, scope_key, record_key)
        UNION
        SELECT linked.observation_id FROM documents JOIN ingestion.observation_document AS linked ON linked.document_id = documents.id
    )
    SELECT identity.entity_id FROM affected AS proof(id)
    JOIN knowledge.identity_evidence AS identity ON identity.observation_id = proof.id
    UNION
    SELECT position.person_id FROM affected AS proof(id)
    JOIN knowledge.dated_position_input AS position
        ON proof.id IN (position.observation_id, position.person_observation_id, position.organization_observation_id);
$$;

-- Both forms of identity evidence are checked against the current projections.
CREATE OR REPLACE FUNCTION read_model.dated_position_fact_is_public(pair knowledge.dated_official_position_fact)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (read_model.dated_position_has_independent_identity((pair).canonical_id, (pair).alias_id) OR (
      EXISTS (
        SELECT FROM knowledge.identity_publication_link AS published
        JOIN knowledge.identity_candidate AS decision ON
            (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version) =
            ((pair).primary_observation_id, (pair).supporting_observation_id, published.method, 1)
            AND (decision.claimant_id, decision.subject_id) = (published.canonical_id, published.alias_id)
            AND decision.state = 'confirmed'
        WHERE (published.canonical_id, published.alias_id, published.method) =
            ((pair).canonical_id, (pair).alias_id, 'official_position_affiliation')
    )
      AND read_model.identity_link_allows_publication((pair).canonical_id, (pair).alias_id)
    ))
      AND NOT read_model.identity_link_excluded((pair).canonical_id, (pair).alias_id)
      AND EXISTS (
          SELECT
          FROM read_model.graph_edge AS lead
          JOIN read_model.graph_edge AS support ON support.edge_id = (pair).supporting_edge_id
          JOIN ingestion.position_observation AS lead_position ON lead_position.observation_id = lead.observation_id
          JOIN ingestion.position_observation AS support_position ON support_position.observation_id = support.observation_id
          JOIN ingestion.person_observation AS lead_person
              ON (lead_person.batch_id, lead_person.source_entity_id) = (lead_position.batch_id, lead_position.person_key)
          JOIN ingestion.person_observation AS support_person
              ON (support_person.batch_id, support_person.source_entity_id) = (support_position.batch_id, support_position.person_key)
          JOIN ingestion.organization_observation AS lead_organization
              ON (lead_organization.batch_id, lead_organization.source_entity_id) = (lead_position.batch_id, lead_position.organization_key)
          JOIN ingestion.organization_observation AS support_organization
              ON (support_organization.batch_id, support_organization.source_entity_id) = (support_position.batch_id, support_position.organization_key)
          WHERE (lead.edge_id, lead.observation_id, lead.from_id, lead.to_id) =
              ((pair).primary_edge_id, (pair).primary_observation_id, (pair).canonical_id, (pair).organization_anchor_id)
            AND (support.observation_id, support.from_id, support.to_id) =
              ((pair).supporting_observation_id, (pair).alias_id, (pair).organization_alias_id)
            AND read_model.ordinary_graph_edge_is_public(lead)
            AND read_model.ordinary_graph_edge_is_public(support)
            AND NOT EXISTS (
                SELECT FROM ingestion.observation_document AS linked
                JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                WHERE linked.observation_id IN (lead.observation_id, lead_person.observation_id, lead_organization.observation_id,
                                                support.observation_id, support_person.observation_id, support_organization.observation_id)
            )
      );
$$;

-- An accepted successor can temporarily hide the positions retained by a competing fact.
CREATE OR REPLACE FUNCTION read_model.dated_position_fact_waits_for_projection(pair knowledge.dated_official_position_fact)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE (decision.claim_observation_id, decision.decision_observation_id, decision.method, decision.rule_version) =
              ((pair).primary_observation_id, (pair).supporting_observation_id, 'official_position_affiliation', 1)
          AND (decision.claimant_id, decision.subject_id) = ((pair).canonical_id, (pair).alias_id)
          AND decision.state = 'confirmed'
    )
    OR read_model.dated_position_has_independent_identity((pair).canonical_id, (pair).alias_id))
      AND NOT read_model.identity_link_excluded((pair).canonical_id, (pair).alias_id)
      AND EXISTS (
          SELECT
          FROM ingestion.position_observation AS position
          JOIN ingestion.batch AS origin ON origin.id = position.batch_id
          WHERE position.observation_id IN ((pair).primary_observation_id, (pair).supporting_observation_id)
            AND read_model.edition_awaits_projection(origin.source, origin.publication_scope)
      )
      AND 2 = (
          SELECT count(DISTINCT position.observation_id)
          FROM ingestion.position_observation AS position
          JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
              (position.batch_id, position.person_key)
          JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id) =
              (position.batch_id, position.organization_key)
          WHERE position.observation_id IN ((pair).primary_observation_id, (pair).supporting_observation_id)
            AND NOT EXISTS (
                SELECT FROM (VALUES (position.observation_id), (person.observation_id), (organization.observation_id)) AS proof(id)
                WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id))
                   OR EXISTS (
                       SELECT FROM ingestion.observation_document AS linked
                       JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                       WHERE linked.observation_id = proof.id
                   )
            )
      );
$$;

CREATE FUNCTION knowledge.reconcile_pending_dated_positions() RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH waiting AS MATERIALIZED (
        SELECT request.first_person, request.second_person
        FROM knowledge.dated_position_recheck AS request
        JOIN knowledge.dated_official_position_fact AS saved ON (saved.canonical_id, saved.alias_id) IN (
            (request.first_person, request.second_person), (request.second_person, request.first_person)
        )
        WHERE EXISTS (
            SELECT FROM ingestion.position_observation AS position
            JOIN ingestion.batch AS origin ON origin.id = position.batch_id
            WHERE position.observation_id IN (saved.primary_observation_id, saved.supporting_observation_id)
              AND read_model.edition_awaits_projection(origin.source, origin.publication_scope)
        )
    ), affected AS (
        DELETE FROM knowledge.dated_position_recheck AS request
        WHERE NOT EXISTS (SELECT FROM waiting WHERE (first_person, second_person) = (request.first_person, request.second_person))
        RETURNING first_person, second_person
    ), expected AS MATERIALIZED (
        SELECT DISTINCT pair.* FROM affected
        CROSS JOIN LATERAL knowledge.dated_position_pairs_for_identity(first_person, second_person) AS pair
    ), removed AS (
        DELETE FROM knowledge.dated_official_position_fact AS saved USING affected
        WHERE (saved.canonical_id, saved.alias_id) IN (
            (affected.first_person, affected.second_person), (affected.second_person, affected.first_person)
        ) AND NOT EXISTS (
            SELECT FROM expected AS pair
            WHERE (pair.primary_observation_id, pair.supporting_observation_id) =
                  (saved.primary_observation_id, saved.supporting_observation_id)
        ) AND NOT read_model.dated_position_fact_waits_for_projection(saved)
    )
    INSERT INTO knowledge.dated_official_position_fact AS saved
    SELECT * FROM expected
    ON CONFLICT (primary_observation_id, supporting_observation_id) DO UPDATE SET
        primary_edge_id = EXCLUDED.primary_edge_id, supporting_edge_id = EXCLUDED.supporting_edge_id,
        canonical_id = EXCLUDED.canonical_id, alias_id = EXCLUDED.alias_id,
        organization_anchor_id = EXCLUDED.organization_anchor_id, organization_alias_id = EXCLUDED.organization_alias_id
    WHERE (saved.primary_edge_id, saved.supporting_edge_id, saved.canonical_id, saved.alias_id,
           saved.organization_anchor_id, saved.organization_alias_id) IS DISTINCT FROM
          (EXCLUDED.primary_edge_id, EXCLUDED.supporting_edge_id, EXCLUDED.canonical_id, EXCLUDED.alias_id,
           EXCLUDED.organization_anchor_id, EXCLUDED.organization_alias_id);
$$;

CREATE OR REPLACE FUNCTION knowledge.rebuild_dated_official_position_facts(
    requested_batch uuid, left_person uuid DEFAULT NULL, right_person uuid DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF left_person IS NOT NULL AND right_person IS NOT NULL THEN
        PERFORM knowledge.queue_dated_positions_for_people(ARRAY[left_person, right_person]);
    ELSIF requested_batch IS NOT NULL THEN
        PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
            SELECT DISTINCT person.id
            FROM ingestion.batch AS requested
            JOIN ingestion.batch AS edition ON (edition.source, edition.publication_scope) =
                (requested.source, requested.publication_scope)
            JOIN ingestion.position_observation AS role ON role.batch_id = edition.id
            JOIN knowledge.identity AS person ON (person.source, person.kind, person.source_entity_id) =
                (edition.source, 'person', role.person_key)
            WHERE requested.id = requested_batch AND role.position_kind = 'elected_mandate'
              AND role.affiliation_identity_role IS NOT NULL
        ));
    ELSE
        PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
            SELECT person_id FROM knowledge.dated_position_input
            UNION SELECT canonical_id FROM knowledge.dated_official_position_fact
        ));
    END IF;
    PERFORM knowledge.reconcile_pending_dated_positions();
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.recheck_dated_official_position_exclusion() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(501794120947239668);
    PERFORM knowledge.queue_dated_positions_for_people(ARRAY(
        SELECT person.id FROM knowledge.identity AS person
        WHERE person.kind = 'person' AND (person.source, person.source_entity_id) IN (
            (NEW.left_source, NEW.left_id), (NEW.right_source, NEW.right_id)
        )
    ));
    RETURN NULL;
END;
$$;

SELECT knowledge.queue_dated_positions_for_people(ARRAY(
    SELECT person_id FROM knowledge.dated_position_input
    UNION SELECT canonical_id FROM knowledge.dated_official_position_fact
));
