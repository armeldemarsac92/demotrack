SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

ALTER TABLE knowledge.identity_resolution_rule
    ADD COLUMN require_distinct_documents boolean NOT NULL DEFAULT false;

CREATE FUNCTION knowledge.identity_documents_are_distinct(first_observation bigint, second_observation bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.observation AS first
        JOIN ingestion.observation AS second ON second.id = second_observation
        JOIN ingestion.batch AS first_batch ON first_batch.id = first.batch_id
        JOIN ingestion.batch AS second_batch ON second_batch.id = second.batch_id
        LEFT JOIN ingestion.observation_document AS first_piece ON first_piece.observation_id = first.id
        LEFT JOIN ingestion.observation_document AS second_piece ON second_piece.observation_id = second.id
        JOIN ingestion.document AS first_document ON first_document.id = coalesce(first_piece.document_id, first_batch.document_id)
        JOIN ingestion.document AS second_document ON second_document.id = coalesce(second_piece.document_id, second_batch.document_id)
        WHERE first.id = first_observation AND first_document.source <> second_document.source
          AND first_document.sha256 <> second_document.sha256
    );
$$;

CREATE OR REPLACE FUNCTION knowledge.exact_identity_candidates(method_key text, version integer, identifiers text[])
RETURNS TABLE (claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint, reference_id text)
LANGUAGE plpgsql STABLE AS $$
DECLARE
    adapter record;
BEGIN
    FOR adapter IN
        SELECT CASE WHEN identifiers IS NOT NULL AND anchor.scoped_proof_lookup IS NOT NULL
                    THEN format('%s($2, $1)', anchor.scoped_proof_lookup) ELSE anchor.proof_view::text END AS anchor_input,
               CASE WHEN identifiers IS NOT NULL AND alias.scoped_proof_lookup IS NOT NULL
                    THEN format('%s($3, $1)', alias.scoped_proof_lookup) ELSE alias.proof_view::text END AS alias_input,
               anchor.source AS anchor_source, alias.source AS alias_source, rule.require_distinct_documents
        FROM knowledge.exact_identity_adapter AS anchor
        JOIN knowledge.exact_identity_adapter AS alias USING (method, rule_version)
        JOIN knowledge.identity_resolution_rule AS rule USING (method, rule_version)
        WHERE (anchor.method, anchor.rule_version) = (method_key, version) AND anchor.is_anchor AND NOT alias.is_anchor
    LOOP
        RETURN QUERY EXECUTE format($pair$
            SELECT anchor.entity_id, alias.entity_id, anchor.observation_id, alias.observation_id, anchor.reference_id
            FROM %s AS anchor JOIN %s AS alias USING (reference_id)
            WHERE anchor.source = $2 AND alias.source = $3
              AND ($1 IS NULL OR anchor.reference_id = ANY($1))
              AND (NOT $4 OR knowledge.identity_documents_are_distinct(anchor.observation_id, alias.observation_id))
            $pair$, adapter.anchor_input, adapter.alias_input)
        USING identifiers, adapter.anchor_source, adapter.alias_source, adapter.require_distinct_documents;
    END LOOP;
END;
$$;

-- A territorial code identifies the regional council only when it is
-- attested as such. It cannot identify another organization in the region.
CREATE VIEW knowledge.regional_council_identifier_proof AS
SELECT projected.source, council.registry_identifiers[1] AS reference_id,
       projected.entity_id, council.observation_id
FROM read_model.projected_identity AS projected
JOIN ingestion.organization_observation AS council ON council.observation_id = projected.observation_id
    AND council.source_entity_id = projected.source_entity_id
JOIN ingestion.batch AS batch ON batch.id = council.batch_id AND
    (batch.source, batch.revision, batch.document_id) = (projected.source, projected.revision, projected.document_id)
CROSS JOIN LATERAL ingestion.public_observation_by_id(council.observation_id) AS official
WHERE projected.kind = 'organization' AND council.organization_kind = 'regional_council'
  AND cardinality(council.registry_identifiers) = 1 AND council.registry_identifiers[1] ~ '^insee:region:[0-9]{2}$'
  AND official.assertion_kind = 'official_record' AND official.kind = 'organization'
  AND read_model.career_edition_is_current(batch.source, batch.revision)
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id = council.observation_id
  );

INSERT INTO knowledge.identity_resolution_rule (method, rule_version, claimant_competition, require_distinct_documents)
VALUES ('exact_regional_council', 1, 'all', true);

INSERT INTO knowledge.exact_identity_adapter (method, rule_version, source, is_anchor, proof_view)
VALUES ('exact_regional_council', 1, 'rne-regional-councillors', true, 'knowledge.regional_council_identifier_proof'),
       ('exact_regional_council', 1, 'idf-regional-councillors', false, 'knowledge.regional_council_identifier_proof');

CREATE VIEW read_model.regional_council_identity_link_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.claim_observation_id, decision.decision_observation_id, decision.reference_id, decision.rule_version, decision.method,
       decision.claim_observation_id AS canonical_observation_id, decision.decision_observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS decision
JOIN knowledge.regional_council_identifier_proof AS anchor
    ON (anchor.entity_id, anchor.observation_id, anchor.reference_id) =
       (decision.claimant_id, decision.claim_observation_id, decision.reference_id)
JOIN knowledge.regional_council_identifier_proof AS alias
    ON (alias.entity_id, alias.observation_id, alias.reference_id) =
       (decision.subject_id, decision.decision_observation_id, decision.reference_id)
JOIN knowledge.exact_identity_adapter AS anchor_adapter
    ON (anchor_adapter.method, anchor_adapter.rule_version, anchor_adapter.source) = (decision.method, decision.rule_version, anchor.source)
    AND anchor_adapter.is_anchor
JOIN knowledge.exact_identity_adapter AS alias_adapter
    ON (alias_adapter.method, alias_adapter.rule_version, alias_adapter.source) = (decision.method, decision.rule_version, alias.source)
    AND NOT alias_adapter.is_anchor
WHERE (decision.method, decision.rule_version, decision.state) = ('exact_regional_council', 1, 'confirmed')
  AND knowledge.identity_documents_are_distinct(anchor.observation_id, alias.observation_id);

-- Only registered equivalents share organization navigation. Other
-- organization links may relate a registrant and legal unit of different kinds.
ALTER TABLE knowledge.identity_publication_proof_adapter
    ADD COLUMN equivalent_organization boolean NOT NULL DEFAULT false;

INSERT INTO knowledge.identity_publication_proof_adapter (method, proof_view, neighbor_view, direct_rule_version, equivalent_organization)
VALUES ('exact_regional_council', 'read_model.regional_council_identity_link_evidence',
        'read_model.regional_council_identity_link_evidence', 1, true);

INSERT INTO knowledge.identity_decision_proof_adapter (method, rule_version, proof_view)
VALUES ('exact_regional_council', 1, 'read_model.regional_council_identity_link_evidence');

CREATE FUNCTION read_model.equivalent_organization_anchor(requested_id uuid) RETURNS uuid
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT (array_agg(DISTINCT proof.canonical_id))[1]
    FROM knowledge.identity_publication_link AS projected
    JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
    CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(projected.canonical_id, projected.alias_id) AS proof
    WHERE projected.alias_id = requested_id AND adapter.equivalent_organization
      AND proof.method = projected.method
      AND read_model.identity_link_allows_publication(projected.canonical_id, projected.alias_id)
    HAVING count(DISTINCT proof.canonical_id) = 1;
$$;

CREATE FUNCTION read_model.equivalent_organization_members(anchor_id uuid) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT ROWS 2 SET jit = off AS $$
    SELECT DISTINCT projected.alias_id
    FROM knowledge.identity_publication_link AS projected
    JOIN knowledge.identity_publication_proof_adapter AS adapter USING (method)
    WHERE projected.canonical_id = anchor_id AND adapter.equivalent_organization
      AND read_model.equivalent_organization_anchor(projected.alias_id) = anchor_id;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
DECLARE
    registered record;
    requested record;
    anchor_id uuid;
BEGIN
    SELECT stored.kind, stored.source INTO registered FROM knowledge.identity AS stored WHERE stored.id = requested_id;
    IF NOT FOUND THEN
        RETURN;
    END IF;
    IF registered.kind <> 'organization' THEN
        RETURN QUERY SELECT * FROM read_model.resolve_graph_node(requested_id);
        RETURN;
    END IF;

    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    anchor_id := coalesce(read_model.equivalent_organization_anchor(requested_id),
                          read_model.documented_graph_organization_anchor(requested_id));
    IF anchor_id IS NULL AND registered.source = 'entreprises' THEN
        anchor_id := read_model.legal_unit_graph_registrant(requested_id);
    END IF;
    IF anchor_id IS NOT NULL THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor_id LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;
    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;

CREATE TABLE knowledge.exact_identity_rule_recheck (
    method text NOT NULL,
    rule_version integer NOT NULL,
    PRIMARY KEY (method, rule_version),
    FOREIGN KEY (method, rule_version) REFERENCES knowledge.identity_resolution_rule (method, rule_version)
);

INSERT INTO knowledge.exact_identity_rule_recheck (method, rule_version)
SELECT DISTINCT adapter.method, adapter.rule_version
FROM knowledge.exact_identity_adapter AS adapter
JOIN knowledge.source_projection AS projected ON projected.source = adapter.source
WHERE adapter.method = 'exact_regional_council';
