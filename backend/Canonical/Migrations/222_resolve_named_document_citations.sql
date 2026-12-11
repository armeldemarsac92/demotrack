ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career', 'official_position_affiliation', 'named_document_citation')
    ),
    ADD CHECK (method <> 'named_document_citation' OR (
        rule_version = 1 AND reference_id ~ '^hatvp-mobility-opinion:[0-9]{4}-([A-Z0-9]+-)?[0-9]{1,6}:[0-9]{4}-[0-9]{2}-[0-9]{2}$'
    )),
    ALTER COLUMN provider_claim_id SET EXPRESSION AS (
        CASE WHEN method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'named_document_citation') THEN claim_observation_id END
    ),
    ALTER COLUMN provider_decision_id SET EXPRESSION AS (
        CASE WHEN method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'named_document_citation') THEN decision_observation_id END
    );

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates',
                   'documented_lobbying_career', 'official_position_affiliation', 'named_document_citation')
    );

CREATE INDEX ethics_opinion_named_reference_idx ON ingestion.ethics_opinion_observation (
    batch_id, opinion_on, (replace(upper(opinion_number COLLATE "C"), '-A-', '-'))
);

-- The catalogue binds a cited number and date to the exact PDF accepted for
-- that scope. Multiple catalogue entries for a number remain competing.
CREATE VIEW knowledge.mobility_opinion_catalogue_reference AS
SELECT catalogue.id AS batch_id, entry.external_id AS scope, opinion.opinion_on, opinion.reference_url,
       normalized.number, 'hatvp-mobility-opinion:' || normalized.number || ':' ||
           to_char(opinion.opinion_on, 'YYYY-MM-DD') AS reference_id
FROM ingestion.source AS source
JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (source.key, source.revision)
JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
    (published.source, published.revision, '')
JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = catalogue.id
JOIN ingestion.observation AS entry ON (entry.batch_id, entry.id) = (catalogue.id, opinion.observation_id)
JOIN ingestion.public_observation_by_id(entry.id) AS proof
    ON proof.assertion_kind = 'official_record' AND opinion.reference_url = ANY(proof.document_references)
CROSS JOIN LATERAL (VALUES (replace(upper(opinion.opinion_number COLLATE "C"), '-A-', '-'))) AS normalized(number)
WHERE source.key = 'ethics' AND catalogue.publication_mode = 'snapshot'
  AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise');

CREATE FUNCTION read_model.mobility_opinion_subject_proof(proof_id bigint)
RETURNS TABLE (entity_id uuid, normalized_name text, scope text, opinion_on date, number text,
               reference_id text, catalogue_batch_id uuid, cited_references text[])
LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    SELECT person.entity_id, person.normalized_name, catalogue.scope, catalogue.opinion_on,
           catalogue.number, catalogue.reference_id, catalogue.batch_id, named.document_references
    FROM read_model.identity_document_proof AS person
    JOIN ingestion.public_observation_by_id(proof_id) AS named
        ON named.id = person.observation_id AND named.assertion_kind = 'official_record'
    JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
        (named.batch_id, person.source, person.revision, person.document_id)
    JOIN ingestion.document AS pdf ON pdf.id = batch.document_id
    JOIN knowledge.mobility_opinion_catalogue_reference AS catalogue
        ON (catalogue.scope, catalogue.opinion_on, catalogue.reference_url) = (batch.publication_scope, named.observed_on, pdf.url)
    WHERE person.observation_id = proof_id AND person.kind = 'person' AND person.source = 'hatvp-mobility-opinions'
      AND person.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
      AND person.normalized_name <> '';
$$;

CREATE FUNCTION knowledge.mobility_opinion_reference_is_unique(catalogue_batch_id uuid, issued_on date, opinion_number text, owner_scope text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT NOT EXISTS (
        SELECT FROM knowledge.mobility_opinion_catalogue_reference AS other
        WHERE (other.batch_id, other.opinion_on, other.number) = (catalogue_batch_id, issued_on, opinion_number)
          AND other.scope <> owner_scope
    );
$$;

-- Check endpoints without resolving another proof. Other proofs can consult
-- the exclusion graph in turn, including this citation. A withdrawn endpoint
-- or a directly denied pair cannot reserve the former anchor.
CREATE FUNCTION read_model.identity_edge_endpoints_are_available(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT NOT EXISTS (
        SELECT FROM knowledge.identity_exclusion_partners(canonical) AS denied WHERE denied = alias
    ) AND EXISTS (
        SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = canonical
    ) AND EXISTS (
        SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = alias
    );
$$;

CREATE VIEW knowledge.named_document_citation_candidate AS
SELECT CASE WHEN priority.keep_citing_anchor THEN citing.entity_id ELSE referenced.entity_id END AS claimant_id,
       CASE WHEN priority.keep_citing_anchor THEN referenced.entity_id ELSE citing.entity_id END AS subject_id,
       CASE WHEN priority.keep_citing_anchor THEN citing.observation_id ELSE referenced.observation_id END AS claim_observation_id,
       CASE WHEN priority.keep_citing_anchor THEN referenced.observation_id ELSE citing.observation_id END AS decision_observation_id,
       catalogue.reference_id,
       CASE WHEN priority.keep_citing_anchor THEN origin.scope ELSE catalogue.scope END AS canonical_scope,
       CASE WHEN priority.keep_citing_anchor THEN catalogue.scope ELSE origin.scope END AS alias_scope
FROM read_model.projected_identity AS citing
JOIN ingestion.observation AS citation ON citation.id = citing.observation_id
CROSS JOIN LATERAL unnest(citation.document_references) AS pointer(reference_id)
JOIN knowledge.mobility_opinion_catalogue_reference AS catalogue ON catalogue.reference_id = pointer.reference_id
JOIN read_model.projected_identity AS referenced ON referenced.source = citing.source
    AND referenced.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
    AND referenced.normalized_name = citing.normalized_name
JOIN LATERAL read_model.mobility_opinion_subject_proof(citing.observation_id) AS origin
    ON origin.entity_id = citing.entity_id AND origin.opinion_on > catalogue.opinion_on
JOIN LATERAL read_model.mobility_opinion_subject_proof(referenced.observation_id) AS target
    ON (target.entity_id, target.scope, target.reference_id) = (referenced.entity_id, catalogue.scope, catalogue.reference_id)
CROSS JOIN LATERAL (VALUES (
    EXISTS (
        SELECT FROM knowledge.identity_publication_link AS existing
        WHERE existing.canonical_id = citing.entity_id AND existing.method <> 'named_document_citation'
          AND read_model.identity_edge_endpoints_are_available(existing.canonical_id, existing.alias_id)
    ) AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS existing
        WHERE existing.canonical_id = referenced.entity_id AND existing.method <> 'named_document_citation'
          AND read_model.identity_edge_endpoints_are_available(existing.canonical_id, existing.alias_id)
    )
)) AS priority(keep_citing_anchor)
WHERE citing.kind = 'person' AND citing.source = 'hatvp-mobility-opinions'
  AND knowledge.mobility_opinion_reference_is_unique(catalogue.batch_id, catalogue.opinion_on, catalogue.number, catalogue.scope);

-- Reads start from the two stored observations. A newer accepted edition or a
-- withdrawn PDF/catalogue entry invalidates the proof before any replay runs.
CREATE VIEW read_model.named_document_citation_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id, candidate.reference_id,
       candidate.rule_version, candidate.method, candidate.claim_observation_id AS canonical_observation_id,
       candidate.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS candidate
JOIN LATERAL read_model.mobility_opinion_subject_proof(candidate.claim_observation_id) AS canonical
    ON canonical.entity_id = candidate.claimant_id
JOIN LATERAL read_model.mobility_opinion_subject_proof(candidate.decision_observation_id) AS alias
    ON alias.entity_id = candidate.subject_id AND alias.normalized_name = canonical.normalized_name
WHERE (candidate.method, candidate.rule_version, candidate.state) = ('named_document_citation', 1, 'confirmed')
  AND (
      (canonical.opinion_on < alias.opinion_on AND canonical.reference_id = candidate.reference_id
       AND canonical.reference_id = ANY(alias.cited_references)
       AND knowledge.mobility_opinion_reference_is_unique(canonical.catalogue_batch_id, canonical.opinion_on, canonical.number, canonical.scope))
      OR
      (alias.opinion_on < canonical.opinion_on AND alias.reference_id = candidate.reference_id
       AND alias.reference_id = ANY(canonical.cited_references)
       AND knowledge.mobility_opinion_reference_is_unique(alias.catalogue_batch_id, alias.opinion_on, alias.number, alias.scope))
  );

CREATE VIEW read_model.publishable_named_document_citation_link AS
SELECT citation.* FROM read_model.named_document_citation_link_evidence AS citation
  -- The shared public graph uses direct anchors. Let other resolved evidence
  -- keep its existing anchor when publishing the citation would create a chain.
WHERE NOT EXISTS (
      SELECT FROM knowledge.identity_publication_link AS other
      WHERE other.method <> 'named_document_citation'
        AND (other.alias_id = citation.canonical_id OR other.canonical_id = citation.alias_id)
        AND read_model.identity_edge_endpoints_are_available(other.canonical_id, other.alias_id)
  );

CREATE VIEW read_model.visible_named_document_citation_link AS
SELECT citation.* FROM read_model.publishable_named_document_citation_link AS citation
WHERE NOT read_model.identity_link_excluded(citation.canonical_id, citation.alias_id);

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
WHERE (decision.method, decision.rule_version) IN (('nominal_document', 2), ('official_position_affiliation', 1), ('named_document_citation', 1))
  AND decision.state = 'confirmed'
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_provider_id'
FROM knowledge.assemblee_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_hatvp_parliament_declaration'
FROM knowledge.hatvp_parliament_identity_link AS link
UNION ALL
SELECT proof.canonical_id, proof.hatvp_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT proof.canonical_id, proof.jorf_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

CREATE OR REPLACE VIEW read_model.identity_link_evidence AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS nominal
UNION ALL
SELECT assembly.* FROM read_model.assemblee_identity_link_evidence AS assembly
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
        NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
        proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
  FROM read_model.hatvp_parliament_identity_link_evidence AS proof
  ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id)
UNION ALL
SELECT government.* FROM read_model.government_identity_link_evidence AS government
WHERE NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS nominal
    WHERE (nominal.canonical_id, nominal.alias_id) = (government.canonical_id, government.alias_id)
)
UNION ALL
SELECT senate.* FROM read_model.senate_biography_identity_link_evidence AS senate
UNION ALL
SELECT lobbying.* FROM read_model.lobbying_documented_identity_link_evidence AS lobbying
UNION ALL
SELECT affiliation.* FROM read_model.official_position_affiliation_link_evidence AS affiliation
UNION ALL
SELECT * FROM read_model.publishable_named_document_citation_link;

CREATE OR REPLACE VIEW read_model.visible_identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE link.method NOT IN ('government_appointment', 'named_document_citation')
  AND CASE link.method
      WHEN 'lobbying_documented_cabinet' THEN read_model.has_complete_cabinet_identity_proof(link.canonical_id, link.alias_id)
      ELSE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
  END
UNION ALL
SELECT * FROM read_model.visible_government_identity_link
UNION ALL
SELECT * FROM read_model.visible_named_document_citation_link;

CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'nominal_document'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_provider_id'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'exact_hatvp_parliament_declaration'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.hatvp_parliament_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'government_appointment'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.government_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'senate_biography_mandates'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.senate_biography_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'documented_lobbying_career'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.lobbying_documented_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'official_position_affiliation'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.official_position_affiliation_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.identity_link_candidate_endpoints AS endpoint WHERE endpoint.method = 'named_document_citation'
          AND (endpoint.canonical_id = member_id OR endpoint.alias_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.publishable_named_document_citation_link AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
END;
$$;

INSERT INTO knowledge.identity_publication_proof_adapter (method, proof_view)
VALUES ('named_document_citation', 'read_model.visible_named_document_citation_link'::regclass);

INSERT INTO knowledge.identity_proof_recheck (requested) VALUES (true) ON CONFLICT DO NOTHING;
