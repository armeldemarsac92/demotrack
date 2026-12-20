-- An identity summary selects one current observation. The index must retain
-- every admitted person observation that can independently attest the act.
-- A replaced record from a complete edition must not borrow the permission
-- of the new identity summary. Separate published scopes and explicitly
-- retained identity records can each contribute their own proof.
CREATE OR REPLACE FUNCTION knowledge.index_named_acts(import_id uuid) RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', 'person', 'named-act', jsonb_build_array(a.act_id, a.role)::text, e.entity_id::text, a.observation_id
    FROM ingestion.named_act a
    JOIN knowledge.identity_evidence e ON e.observation_id = a.observation_id
    JOIN ingestion.observation o ON o.id = a.observation_id
    JOIN ingestion.person_observation person ON person.observation_id = a.observation_id
    WHERE o.visibility = 'public' AND o.assertion_kind = 'official_record' AND person.normalized_name <> ''
      AND (EXISTS (SELECT FROM knowledge.maintained_batch current_edition WHERE current_edition.id = o.batch_id)
           OR EXISTS (SELECT FROM read_model.projected_identity current_record
                      WHERE (current_record.entity_id, current_record.observation_id) = (e.entity_id, a.observation_id)))
      AND (import_id IS NULL OR o.batch_id = import_id)
    ON CONFLICT DO NOTHING
$$;

SELECT knowledge.index_named_acts(NULL);

-- All named observations in the requested act/role blocks are visible to the
-- policy, including witnesses whose identity summary points to another record.
CREATE VIEW knowledge.named_act_holder AS
SELECT a.act_id, a.role, a.cited_acts, admitted.entity_id, admitted.normalized_name, a.observation_id,
       admitted.observed_on, admitted.document_references, admitted.publication_scope
FROM ingestion.named_act a
CROSS JOIN LATERAL (
    SELECT e.entity_id, person.normalized_name, proof.observed_on, proof.document_references, b.publication_scope
    FROM knowledge.reconciliation_candidate_evidence cell
    JOIN knowledge.identity_evidence e ON e.observation_id = cell.observation_id AND e.entity_id = cell.representative::uuid
    JOIN ingestion.person_observation person ON person.observation_id = cell.observation_id
    CROSS JOIN LATERAL (
        SELECT batch_id, observed_on, document_references FROM ingestion.public_observation
        WHERE id = a.observation_id AND assertion_kind = 'official_record' AND btrim(locator) <> '' LIMIT 1
    ) proof
    JOIN ingestion.batch b ON b.id = proof.batch_id
    JOIN ingestion.document doc ON doc.id = b.document_id
    WHERE cell.observation_id = a.observation_id
      AND (cell.visibility_scope, cell.target_kind, cell.block_kind, cell.block_value) =
          ('public', 'person', 'named-act', jsonb_build_array(a.act_id, a.role)::text)
      AND (b.publication_scope <> '' OR EXISTS (
               SELECT FROM knowledge.source_projection current_edition
               WHERE (current_edition.source, current_edition.revision) = (b.source, b.revision))
           OR EXISTS (SELECT FROM read_model.projected_identity current_record
                      WHERE (current_record.entity_id, current_record.observation_id) = (e.entity_id, a.observation_id)))
      AND read_model.observation_is_published(a.observation_id)
      AND EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = e.entity_id OFFSET 0)
      AND (NOT a.needs_registration OR EXISTS (
        SELECT FROM ingestion.act_registration r
        JOIN ingestion.observation line ON line.id = r.observation_id
        WHERE r.act_id = a.act_id AND r.url = ANY(line.document_references)
          AND line.assertion_kind = 'official_record' AND line.observed_on = proof.observed_on
          AND (read_model.observation_is_published(line.id) OR EXISTS (
              SELECT FROM read_model.prevention_proof retained WHERE retained.id = line.id))
        HAVING count(DISTINCT (line.external_id, r.url)) = 1 AND bool_or(r.url = doc.url)
    ))
    LIMIT 1
) admitted
WHERE EXISTS (
    SELECT FROM ingestion.named_act pointer
    WHERE cardinality(pointer.cited_acts) > 0 AND pointer.role = a.role
      AND (pointer.act_id = a.act_id OR pointer.cited_acts @> ARRAY[a.act_id])
);

-- Both candidate selection and verification of a stored pair require
-- the same literal, dated reference between the two pieces.
CREATE FUNCTION knowledge.cites_named_act(earlier knowledge.named_act_holder, later knowledge.named_act_holder)
RETURNS boolean LANGUAGE sql IMMUTABLE AS $$
    SELECT earlier.role = later.role AND earlier.normalized_name = later.normalized_name
       AND earlier.act_id = ANY(later.cited_acts) AND earlier.act_id = ANY(later.document_references)
       AND earlier.observed_on < later.observed_on AND earlier.entity_id <> later.entity_id
$$;

-- Selection supplies the exact cited and citing observations. The holder
-- compatibility and publication decisions are made together in DocumentCitations.
DO $migration$
DECLARE reference_collation regcollation;
BEGIN
    SELECT attcollation INTO STRICT reference_collation FROM pg_attribute
    WHERE attrelid = 'knowledge.named_document_citation_candidate'::regclass AND attname = 'reference_id';
    EXECUTE format($view$
CREATE OR REPLACE VIEW knowledge.named_document_citation_candidate AS
SELECT earlier.entity_id AS claimant_id, later.entity_id AS subject_id,
       earlier.observation_id AS claim_observation_id, later.observation_id AS decision_observation_id,
       earlier.act_id COLLATE %s AS reference_id, earlier.publication_scope AS canonical_scope, later.publication_scope AS alias_scope
FROM knowledge.named_act_holder later
JOIN knowledge.named_act_holder earlier ON knowledge.cites_named_act(earlier, later)
WHERE cardinality(later.cited_acts) > 0
    $view$, reference_collation);
END;
$migration$;

CREATE VIEW read_model.named_act_independent_anchor AS
SELECT canonical_id, alias_id FROM read_model.identified_person_link
UNION ALL SELECT canonical_id, alias_id FROM read_model.career_identity
UNION ALL SELECT canonical_id, alias_id FROM read_model.cited_assignment
UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor;

-- The restored publisher may already contain the citation being evaluated.
-- Consult its independent proof adapters with that method explicitly excluded.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.named_act_independent_anchor AS
        SELECT p.canonical_id, p.alias_id FROM knowledge.identity_publication_link p
        WHERE p.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'documented_lobbying_career', 'nominal_document')
          AND EXISTS (
              SELECT FROM read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id, true, ARRAY['named_document_citation']) proof
              WHERE proof.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration',
                                     'lobbying_documented_cabinet', 'lobbying_documented_management', 'nominal_document')
          )
        UNION ALL SELECT canonical_id, alias_id FROM knowledge.current_career_support
        UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor;
    END IF;
END;
$$;

-- Decisions retain the real observations even where one observation belongs to
-- an independently linked alias of the published representative.
-- A page can resolve the same pair several times. Reuse its plan, and
-- check current rights and independent supports on each lookup.
CREATE FUNCTION read_model.named_citation_supported(c knowledge.identity_candidate)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    WITH holders AS MATERIALIZED (
        SELECT h AS piece, endpoint.witness, endpoint.representative
        FROM (VALUES (c.claim_observation_id, c.claimant_id), (c.decision_observation_id, c.subject_id))
            endpoint(witness, representative)
        JOIN ingestion.named_act a ON a.observation_id = endpoint.witness
        JOIN knowledge.named_act_holder h ON (h.act_id, h.role) = (a.act_id, a.role)
    )
    SELECT EXISTS (
        SELECT FROM holders earlier, holders later
        WHERE (earlier.piece).observation_id = earlier.witness AND (later.piece).observation_id = later.witness
          AND (earlier.piece).act_id = c.reference_id AND knowledge.cites_named_act(earlier.piece, later.piece)
    )
    -- The index backfill may reveal a competing holder before the next projection.
    AND NOT EXISTS (
        SELECT FROM holders holder
        WHERE (holder.piece).entity_id <> holder.representative
          AND (NOT EXISTS (SELECT FROM read_model.named_act_independent_anchor
                          WHERE (canonical_id, alias_id) = (holder.representative, (holder.piece).entity_id))
               OR EXISTS (SELECT FROM read_model.named_act_independent_anchor
                          WHERE (alias_id = (holder.piece).entity_id AND canonical_id <> holder.representative)
                             OR canonical_id = (holder.piece).entity_id))
    );
$$;

CREATE VIEW read_model.named_document_citation_evidence AS
SELECT c.claimant_id AS canonical_id, c.subject_id AS alias_id,
       c.claim_observation_id, c.decision_observation_id, c.reference_id, c.rule_version, c.method,
       c.claim_observation_id AS canonical_observation_id, c.decision_observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM knowledge.identity_candidate c
WHERE (c.method, c.rule_version, c.state) = ('named_document_citation', 1, 'confirmed')
  AND read_model.named_citation_supported(c);

DO $$
DECLARE old_constraint text;
BEGIN
    IF to_regclass('read_model.named_document_citation_link_evidence') IS NOT NULL THEN
        -- Keep the restored exclusion filter, and replace only its evidence input.
        CREATE OR REPLACE VIEW read_model.named_document_citation_link_evidence AS
        SELECT * FROM read_model.named_document_citation_evidence;
    ELSE
        CREATE OR REPLACE VIEW read_model.visible_named_document_citation_link AS
        SELECT c.canonical_id, c.alias_id, c.method, c.rule_version, c.reference_id,
               c.canonical_observation_id, c.alias_observation_id
        FROM read_model.named_document_citation_evidence c
        WHERE NOT EXISTS (
            SELECT FROM read_model.named_act_independent_anchor existing
            WHERE (existing.alias_id = c.alias_id AND existing.canonical_id <> c.canonical_id)
               OR existing.alias_id = c.canonical_id OR existing.canonical_id = c.alias_id
        );
    END IF;

    -- Historical databases restricted this method to the then-supported act format.
    -- Use the authority, number and date contract of all qualified act identifiers.
    FOR old_constraint IN SELECT conname FROM pg_constraint
        WHERE conrelid = 'knowledge.identity_candidate'::regclass AND contype = 'c'
          AND strpos(pg_get_constraintdef(oid), 'named_document_citation') > 0
    LOOP
        EXECUTE format('ALTER TABLE knowledge.identity_candidate DROP CONSTRAINT %I', old_constraint);
    END LOOP;
    ALTER TABLE knowledge.identity_candidate ADD CONSTRAINT qualified_named_act_citation
        CHECK (method <> 'named_document_citation' OR
               (rule_version = 1 AND reference_id ~ '^[^:]+:.+:[0-9]{4}-[0-9]{2}-[0-9]{2}$'));
END;
$$;
