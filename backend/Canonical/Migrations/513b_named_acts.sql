-- The person and the catalogue line are independent observations. A person
-- carries only references explicitly attested for that role in that act.
CREATE TABLE ingestion.named_act (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.person_observation(observation_id) ON DELETE CASCADE,
    act_id text NOT NULL CHECK (act_id <> ''),
    role text NOT NULL CHECK (role <> ''),
    cited_acts text[] NOT NULL,
    needs_registration boolean NOT NULL
);
CREATE INDEX named_act_pointer ON ingestion.named_act(observation_id) WHERE cardinality(cited_acts) > 0;
CREATE TABLE ingestion.act_registration (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation(id) ON DELETE CASCADE,
    act_id text NOT NULL CHECK (act_id <> ''),
    url text NOT NULL CHECK (url <> '')
);
CREATE INDEX act_registration_reference ON ingestion.act_registration(act_id);

-- A person may have multiple independent proofs. Let a lookup by observation
-- reach the retained entry before checking that one piece for restrictions.
CREATE OR REPLACE VIEW read_model.prevention_proof AS
SELECT record.observation_id AS id, proof.external_id, proof.kind, proof.locator, proof.assertion_kind, proof.document_references,
       record.source, record.document_id
FROM read_model.prevention_record record
JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = record.observation_id LIMIT 1
) proof ON true
WHERE NOT EXISTS (
      SELECT FROM ingestion.observation_withdrawal_key AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.recusal_reference_alias AS alias
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = record.source
          AND (withdrawal.scope, withdrawal.external_id) = (alias.scope, alias.external_id)
      WHERE alias.observation_id = proof.id AND proof.kind = 'recusal'
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS hidden ON hidden.id = linked.document_id
      WHERE linked.observation_id = proof.id
  );

-- Map historical admissions once. At the time these editions were captured
-- the qualified reference and role were implicit in the source adapter.
INSERT INTO ingestion.act_registration (observation_id, act_id, url)
SELECT e.observation_id,
       'hatvp-mobility-opinion:' || replace(upper(e.opinion_number COLLATE "C"), '-A-', '-') || ':' ||
           to_char(e.opinion_on, 'YYYY-MM-DD'), e.reference_url
FROM ingestion.ethics_opinion_observation e
WHERE e.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
                     'Création / reprise d''entreprise');

INSERT INTO ingestion.named_act (observation_id, act_id, role, cited_acts, needs_registration)
SELECT p.observation_id, registered.act_id, 'subject',
       ARRAY(SELECT ref FROM unnest(proof.document_references) ref WHERE starts_with(ref, 'hatvp-mobility-opinion:')), true
FROM ingestion.batch b
JOIN ingestion.document doc ON doc.id = b.document_id
JOIN ingestion.person_observation p ON p.batch_id = b.id
JOIN ingestion.observation proof ON proof.id = p.observation_id
CROSS JOIN LATERAL (
    SELECT min(r.act_id) AS act_id
    FROM ingestion.act_registration r JOIN ingestion.observation line ON line.id = r.observation_id
    WHERE (line.external_id, line.observed_on, r.url) = (b.publication_scope, proof.observed_on, doc.url)
    HAVING count(DISTINCT r.act_id) = 1
) registered
WHERE b.source = 'hatvp-mobility-opinions' AND p.source_entity_id = b.source || ':' || b.publication_scope || ':subject';

CREATE FUNCTION knowledge.index_named_acts(import_id uuid) RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', 'person', 'named-act', jsonb_build_array(a.act_id, a.role)::text, i.entity_id::text, a.observation_id
    FROM ingestion.named_act a
    JOIN ingestion.observation o ON o.id = a.observation_id
    JOIN read_model.projected_identity i ON i.observation_id = a.observation_id
    WHERE (import_id IS NULL OR o.batch_id = import_id) AND o.visibility = 'public'
      AND o.assertion_kind = 'official_record' AND i.kind = 'person' AND i.normalized_name <> ''
    ON CONFLICT DO NOTHING
$$;

SELECT knowledge.index_named_acts(NULL);

-- Only read published people in the requested act/role blocks. Reading the
-- live person proof also guards the individual lines of a composite reading.
-- Restored views use the C collation for the identifier. PostgreSQL
-- requires the original column collation when preserving dependent views.
DO $migration$
DECLARE reference_collation regcollation;
BEGIN
    SELECT attcollation INTO STRICT reference_collation FROM pg_attribute
    WHERE attrelid = 'knowledge.named_document_citation_candidate'::regclass AND attname = 'reference_id';
    EXECUTE format($view$
CREATE OR REPLACE VIEW knowledge.named_document_citation_candidate AS
WITH requested AS MATERIALIZED (
    SELECT DISTINCT ref, role
    FROM ingestion.named_act a CROSS JOIN LATERAL unnest(a.cited_acts || a.act_id) ref
    WHERE cardinality(a.cited_acts) > 0
), people AS MATERIALIZED (
    SELECT a.act_id, a.role, a.cited_acts, p.entity_id, p.normalized_name, p.observation_id,
           proof.observed_on, proof.document_references, b.publication_scope,
           count(*) OVER (PARTITION BY a.act_id, a.role) AS holders
    FROM requested request
    JOIN knowledge.reconciliation_candidate_evidence cell
        ON (cell.visibility_scope, cell.target_kind, cell.block_kind, cell.block_value) =
           ('public', 'person', 'named-act', jsonb_build_array(request.ref, request.role)::text)
    JOIN ingestion.named_act a ON (a.observation_id, a.act_id, a.role) =
        (cell.observation_id, request.ref, request.role)
    CROSS JOIN LATERAL (
        SELECT entity_id, observation_id, normalized_name, document_id FROM read_model.published_identity
        WHERE observation_id = a.observation_id AND entity_id = cell.representative::uuid LIMIT 1
    ) p
    CROSS JOIN LATERAL (
        SELECT batch_id, observed_on, document_references FROM ingestion.public_observation
        WHERE id = p.observation_id AND assertion_kind = 'official_record' AND btrim(locator) <> '' LIMIT 1
    ) proof
    JOIN ingestion.batch b ON b.id = proof.batch_id
    JOIN ingestion.document doc ON doc.id = b.document_id
    WHERE NOT a.needs_registration OR EXISTS (
        SELECT FROM ingestion.act_registration r
        JOIN ingestion.observation line ON line.id = r.observation_id
        WHERE r.act_id = a.act_id AND r.url = ANY(line.document_references)
          AND line.assertion_kind = 'official_record' AND line.observed_on = proof.observed_on
          AND (read_model.observation_is_published(line.id) OR EXISTS (
              SELECT FROM read_model.prevention_proof retained WHERE retained.id = line.id))
        HAVING count(DISTINCT (line.external_id, r.url)) = 1 AND bool_or(r.url = doc.url)
    )
)
SELECT earlier.entity_id AS claimant_id, later.entity_id AS subject_id,
       earlier.observation_id AS claim_observation_id, later.observation_id AS decision_observation_id,
       earlier.act_id COLLATE %s AS reference_id, earlier.publication_scope AS canonical_scope, later.publication_scope AS alias_scope
FROM people later
JOIN people earlier ON earlier.role = later.role AND earlier.normalized_name = later.normalized_name
    AND earlier.act_id = ANY(later.cited_acts) AND earlier.act_id = ANY(later.document_references)
WHERE earlier.holders = 1 AND later.holders = 1 AND earlier.observed_on < later.observed_on
  AND earlier.entity_id <> later.entity_id
    $view$, reference_collation);
END;
$migration$;

-- An upgraded database has its own exclusion filter above this evidence view.
-- Keep it and the original direction of every surviving, confirmed decision.
DO $$
BEGIN
    IF to_regclass('read_model.named_document_citation_link_evidence') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.named_document_citation_link_evidence AS
        SELECT c.claimant_id AS canonical_id, c.subject_id AS alias_id,
               c.claim_observation_id, c.decision_observation_id, c.reference_id, c.rule_version, c.method,
               c.claim_observation_id AS canonical_observation_id, c.decision_observation_id AS alias_observation_id,
               NULL::text AS provider_entity_id
        FROM knowledge.identity_candidate c
        JOIN knowledge.named_document_citation_candidate p ON c.reference_id = p.reference_id
            AND (c.claim_observation_id, c.decision_observation_id, c.claimant_id, c.subject_id) IN (
                (p.claim_observation_id, p.decision_observation_id, p.claimant_id, p.subject_id),
                (p.decision_observation_id, p.claim_observation_id, p.subject_id, p.claimant_id))
        WHERE (c.method, c.rule_version, c.state) = ('named_document_citation', 1, 'confirmed');
    END IF;
END;
$$;

-- A decision being evaluated cannot itself hide a competing holder proof.
-- In particular, holder_identity already applies the named-citation veto.
CREATE VIEW read_model.independent_holder_anchor AS
SELECT DISTINCT proof.canonical_id, proof.alias_id
FROM read_model.official_holder_current_proof_group proof
WHERE (SELECT count(*) FROM read_model.projected_identity p
       WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
         AND read_model.observation_is_published(p.observation_id)) = 2;

DO $$
BEGIN
    IF to_regclass('knowledge.identity_exclusion') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.independent_holder_anchor AS
        SELECT DISTINCT proof.canonical_id, proof.alias_id
        FROM read_model.official_holder_current_proof_group proof
        WHERE (SELECT count(*) FROM read_model.projected_identity p
               WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
                 AND read_model.observation_is_published(p.observation_id)) = 2
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id, ARRAY['named_document_citation'])
          AND NOT EXISTS (
              SELECT FROM knowledge.identity_publication_link prior
              CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(
                  prior.canonical_id, prior.alias_id, true, ARRAY['official_holder_attestation', 'named_document_citation']
              ) supported
              WHERE prior.method NOT IN ('official_holder_attestation', 'named_document_citation')
                AND (prior.alias_id = proof.canonical_id OR
                     (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id))
          );
    END IF;
END;
$$;
