ALTER TABLE knowledge.identity_candidate
    DROP CONSTRAINT identity_candidate_method_check,
    ADD CONSTRAINT identity_candidate_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates')
    ),
    ADD CHECK (method <> 'senate_biography_mandates' OR (
        rule_version = 1 AND reference_id ~ '^senat:person:[A-Za-z0-9]{6}$'
    )),
    ADD COLUMN senate_biography_canonical_person_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'senate_biography_mandates' THEN claim_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id),
    ADD COLUMN senate_biography_alias_person_id bigint GENERATED ALWAYS AS (
        CASE WHEN method = 'senate_biography_mandates' THEN decision_observation_id END
    ) STORED REFERENCES ingestion.person_observation (observation_id);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_method_check,
    ADD CONSTRAINT identity_resolution_transition_method_check CHECK (
        method IN ('nominal_document', 'exact_provider_id', 'exact_hatvp_parliament_declaration',
                   'government_appointment', 'exact_legal_unit_siren', 'senate_biography_mandates')
    );

CREATE FUNCTION knowledge.senate_mandate_ids_are_valid(mandate_ids bigint[])
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT cardinality(mandate_ids) > 0 AND mandate_ids = ARRAY(
        SELECT DISTINCT id FROM unnest(mandate_ids) AS mandate(id) WHERE id > 0 ORDER BY id
    );
$$;

CREATE TABLE knowledge.senate_biography_decision_evidence (
    transition_id bigint PRIMARY KEY,
    senate_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    biography_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    senate_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    biography_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    biography_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    first_mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    last_mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    mandate_observation_ids bigint[] NOT NULL CHECK (
        knowledge.senate_mandate_ids_are_valid(mandate_observation_ids)
        AND first_mandate_observation_id = ANY (mandate_observation_ids)
        AND last_mandate_observation_id = ANY (mandate_observation_ids)
    ),
    rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    method text GENERATED ALWAYS AS ('senate_biography_mandates'::text) STORED NOT NULL,
    FOREIGN KEY (transition_id, canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_resolution_transition (id, claim_observation_id, decision_observation_id, rule_version, method)
);

CREATE FUNCTION read_model.senate_biography_proofs_are_public(actor_key text, proof_ids bigint[])
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT NOT EXISTS (
        SELECT FROM unnest(proof_ids) AS proof(id)
        LEFT JOIN LATERAL (SELECT id FROM ingestion.public_observation WHERE id = proof.id LIMIT 1) AS visible ON true
        WHERE visible.id IS NULL OR EXISTS (
            SELECT FROM ingestion.observation_document AS linked
            JOIN ingestion.withdrawn_document AS withdrawal ON withdrawal.id = linked.document_id
            WHERE linked.observation_id = proof.id
        )
    ) AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('senat', 'senat-votes') AND withdrawal.scope = 'observation'
          AND withdrawal.external_id IN (actor_key, split_part(actor_key, ':', 3), 'canonical:person:' || actor_key)
    ) AND NOT EXISTS (
        -- A short key with no accepted actor evidence may affect any actor.
        SELECT FROM knowledge.senate_mandate_withdrawal_dependency AS dependency
        WHERE dependency.actor_key = senate_biography_proofs_are_public.actor_key OR dependency.status = 'unresolved'
    );
$$;

CREATE VIEW read_model.senate_biography_identity_candidate AS
WITH current_batches AS (
    SELECT batch.id, batch.source, batch.revision
    FROM knowledge.source_projection AS projected
    JOIN ingestion.batch AS batch USING (source, revision)
    JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
    JOIN ingestion.document AS edition ON edition.id = batch.document_id
    -- Earlier mappings discarded rejected elusen rows and cannot attest complete coverage for an actor.
    WHERE batch.publication_scope = '' AND (
        batch.source = 'biographies' OR (
            batch.source = 'senat' AND edition.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
            AND edition.version = 'export_sens.sql:mandates-v2'
        )
    )
), biography_roles AS MATERIALIZED (
    SELECT batch.id AS batch_id, biography.entity_id AS alias_id, biography.observation_id AS alias_observation_id,
           lower(btrim(biography.display_name)) AS name, role.observation_id AS position_observation_id,
           organization.observation_id AS organization_observation_id,
           role.effective_from AS earliest_first,
           read_model.career_date_boundary(role.effective_from, role.effective_from_precision, NULL, true)::date AS latest_first,
           role.effective_to AS earliest_last,
           read_model.career_date_boundary(role.effective_to, role.effective_to_precision, NULL, true)::date AS latest_last
    FROM current_batches AS batch
    JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
    JOIN read_model.projected_position AS published_role ON published_role.observation_id = role.observation_id
    JOIN read_model.projected_identity AS biography ON biography.entity_id = published_role.person_id
        AND (biography.source, biography.revision) = (batch.source, batch.revision)
    JOIN ingestion.person_observation AS person ON person.observation_id = biography.observation_id
        AND (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
    JOIN ingestion.organization_observation AS organization
        ON (organization.batch_id, organization.source_entity_id) = (role.batch_id, role.organization_key)
    JOIN ingestion.observation_document AS role_document ON role_document.observation_id = role.observation_id
    JOIN ingestion.observation_document AS person_document
        ON (person_document.observation_id, person_document.document_id) = (biography.observation_id, role_document.document_id)
    JOIN ingestion.observation_document AS organization_document
        ON (organization_document.observation_id, organization_document.document_id) = (organization.observation_id, role_document.document_id)
    JOIN ingestion.document AS notice ON (notice.id, notice.source) = (role_document.document_id, batch.source)
    JOIN ingestion.observation AS role_proof ON role_proof.id = role.observation_id
    JOIN ingestion.observation AS person_proof ON person_proof.id = biography.observation_id
    JOIN ingestion.observation AS organization_proof ON organization_proof.id = organization.observation_id
    WHERE batch.source = 'biographies' AND organization.display_name = 'Sénat' AND organization.sector = 'public'
      AND starts_with(notice.url, 'https://')
      AND lower(btrim(role.title)) ~ '^(mandat de )?sénat(eur|rice)($|,.*| (de |du |des |d[’'']).*)'
      AND role.effective_from_precision IN ('year', 'month', 'day')
      AND role.effective_to_precision IN ('year', 'month', 'day')
      AND NOT role.temporal_conflict AND role.temporal_status <> 'planned'
      AND role_proof.visibility = 'public' AND role_proof.assertion_kind = 'official_record' AND btrim(role_proof.locator) <> ''
      AND person_proof.visibility = 'public' AND person_proof.assertion_kind = 'official_record' AND btrim(person_proof.locator) <> ''
      AND organization_proof.visibility = 'public' AND organization_proof.assertion_kind = 'official_record'
), senate_actors AS (
    SELECT batch.id AS batch_id, actor.entity_id AS canonical_id, actor.observation_id AS canonical_observation_id,
           actor.source_entity_id AS actor_key, lower(btrim(actor.display_name)) AS name,
           chamber.observation_id AS organization_observation_id
    FROM current_batches AS batch
    JOIN read_model.projected_identity AS actor ON (actor.source, actor.revision) = (batch.source, batch.revision)
    JOIN ingestion.person_observation AS person ON person.observation_id = actor.observation_id
        AND (person.batch_id, person.source_entity_id) = (batch.id, actor.source_entity_id)
    JOIN ingestion.observation AS actor_proof ON actor_proof.id = actor.observation_id
    JOIN ingestion.organization_observation AS chamber
        ON (chamber.batch_id, chamber.source_entity_id) = (batch.id, 'senat:org:senat')
    JOIN ingestion.observation AS chamber_proof ON chamber_proof.id = chamber.observation_id
    WHERE batch.source = 'senat' AND actor.kind = 'person'
      AND actor.source_entity_id ~ '^senat:person:[A-Za-z0-9]{6}$'
      AND actor_proof.visibility = 'public' AND actor_proof.assertion_kind = 'official_record' AND btrim(actor_proof.locator) <> ''
      AND chamber_proof.visibility = 'public' AND chamber_proof.assertion_kind = 'official_record'
      AND EXISTS (SELECT FROM biography_roles AS role WHERE role.name = lower(btrim(actor.display_name)))
), compatible_proofs AS (
    SELECT actor.canonical_id, role.alias_id, actor.batch_id AS senate_batch_id, role.batch_id AS biography_batch_id,
           actor.canonical_observation_id, actor.actor_key, role.alias_observation_id,
           actor.organization_observation_id AS senate_organization_observation_id,
           role.organization_observation_id AS biography_organization_observation_id,
           role.position_observation_id AS biography_position_observation_id,
           bounds.first_mandate_observation_id, bounds.last_mandate_observation_id, bounds.mandate_observation_ids,
           count(*) OVER (PARTITION BY actor.canonical_id, role.alias_id) AS pair_proofs
    FROM senate_actors AS actor
    CROSS JOIN LATERAL (
        -- Every term must be coherent. The two dates define the outer bounds even when service has gaps.
        SELECT min(term.effective_from) AS first_start, max(term.effective_to) AS last_end,
               (array_agg(term.observation_id ORDER BY term.effective_from, proof.external_id))[1] AS first_mandate_observation_id,
               (array_agg(term.observation_id ORDER BY term.effective_to DESC, term.effective_from, proof.external_id))[1] AS last_mandate_observation_id,
               array_agg(term.observation_id ORDER BY term.observation_id) AS mandate_observation_ids
        FROM ingestion.position_observation AS term
        JOIN ingestion.observation AS proof ON proof.id = term.observation_id
        WHERE (term.batch_id, term.person_key) = (actor.batch_id, actor.actor_key)
          AND (term.organization_key = 'senat:org:senat' OR term.title IN ('Mandat de sénateur', 'Mandat de sénatrice'))
        HAVING bool_and(
            term.organization_key = 'senat:org:senat' AND term.position_kind = 'parliamentary_mandate'
            AND term.title IN ('Mandat de sénateur', 'Mandat de sénatrice') AND NOT term.temporal_conflict
            AND term.effective_from IS NOT NULL AND term.effective_to IS NOT NULL AND term.effective_from <= term.effective_to
            AND coalesce(term.effective_from_precision, 'day') = 'day' AND coalesce(term.effective_to_precision, 'day') = 'day'
            AND proof.visibility = 'public' AND proof.assertion_kind = 'official_record' AND btrim(proof.locator) <> ''
        )
    ) AS bounds
    JOIN biography_roles AS role ON role.name = actor.name
        AND bounds.first_start BETWEEN role.earliest_first AND role.latest_first
        AND bounds.last_end BETWEEN role.earliest_last AND role.latest_last
)
SELECT canonical_id, alias_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
       senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
       first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids, actor_key
FROM compatible_proofs AS proof
WHERE NOT EXISTS (
      SELECT FROM compatible_proofs AS duplicate
      WHERE duplicate.pair_proofs > 1
        AND (duplicate.canonical_id = proof.canonical_id OR duplicate.alias_id = proof.alias_id)
  )
  AND read_model.senate_biography_proofs_are_public(actor_key, mandate_observation_ids || ARRAY[
      canonical_observation_id, alias_observation_id, senate_organization_observation_id,
      biography_organization_observation_id, biography_position_observation_id
  ]);

-- Legacy mandate arrays represented sets without a defined order.
UPDATE knowledge.senate_biography_identity_link AS link
SET mandate_observation_ids = ARRAY(
    SELECT id FROM unnest(link.mandate_observation_ids) AS mandate(id) ORDER BY id
);

WITH current_proofs AS MATERIALIZED (
    SELECT * FROM read_model.senate_biography_identity_candidate
), legacy_proofs AS MATERIALIZED (
    SELECT link.*, actor.source_entity_id AS actor_key,
           CASE WHEN current_proof.canonical_id IS NULL THEN 'superseded' ELSE 'confirmed' END AS state
    FROM knowledge.senate_biography_identity_link AS link
    JOIN ingestion.batch AS senate ON senate.id = link.senate_batch_id AND senate.source = 'senat'
    JOIN ingestion.batch AS biography ON biography.id = link.biography_batch_id AND biography.source = 'biographies'
    JOIN ingestion.person_observation AS actor
        ON (actor.observation_id, actor.batch_id) = (link.canonical_observation_id, senate.id)
    JOIN ingestion.person_observation AS subject
        ON (subject.observation_id, subject.batch_id) = (link.alias_observation_id, biography.id)
    JOIN knowledge.identity AS canonical ON canonical.id = link.canonical_id
        AND (canonical.source, canonical.kind, canonical.source_entity_id) = (senate.source, 'person', actor.source_entity_id)
    JOIN knowledge.identity AS alias ON alias.id = link.alias_id
        AND (alias.source, alias.kind, alias.source_entity_id) = (biography.source, 'person', subject.source_entity_id)
    JOIN ingestion.organization_observation AS chamber
        ON (chamber.observation_id, chamber.batch_id, chamber.source_entity_id) =
           (link.senate_organization_observation_id, senate.id, 'senat:org:senat')
    JOIN ingestion.organization_observation AS institution
        ON (institution.observation_id, institution.batch_id) = (link.biography_organization_observation_id, biography.id)
    JOIN ingestion.position_observation AS role
        ON (role.observation_id, role.batch_id, role.person_key, role.organization_key) =
           (link.biography_position_observation_id, biography.id, subject.source_entity_id, institution.source_entity_id)
    LEFT JOIN current_proofs AS current_proof
        ON (current_proof.canonical_id, current_proof.alias_id, current_proof.senate_batch_id, current_proof.biography_batch_id,
            current_proof.canonical_observation_id, current_proof.alias_observation_id,
            current_proof.senate_organization_observation_id, current_proof.biography_organization_observation_id,
            current_proof.biography_position_observation_id, current_proof.first_mandate_observation_id,
            current_proof.last_mandate_observation_id, current_proof.mandate_observation_ids) =
           (link.canonical_id, link.alias_id, link.senate_batch_id, link.biography_batch_id,
            link.canonical_observation_id, link.alias_observation_id,
            link.senate_organization_observation_id, link.biography_organization_observation_id,
            link.biography_position_observation_id, link.first_mandate_observation_id,
            link.last_mandate_observation_id, link.mandate_observation_ids)
        AND NOT EXISTS (
            SELECT FROM current_proofs AS rival
            WHERE (rival.canonical_id = link.canonical_id AND rival.alias_id <> link.alias_id)
               OR (rival.alias_id = link.alias_id AND rival.canonical_id <> link.canonical_id)
        )
    WHERE actor.source_entity_id ~ '^senat:person:[A-Za-z0-9]{6}$'
      AND knowledge.senate_mandate_ids_are_valid(link.mandate_observation_ids)
      AND link.first_mandate_observation_id = ANY (link.mandate_observation_ids)
      AND link.last_mandate_observation_id = ANY (link.mandate_observation_ids)
      AND NOT EXISTS (
          SELECT FROM unnest(link.mandate_observation_ids) AS mandate(id)
          WHERE NOT EXISTS (
              SELECT FROM ingestion.position_observation AS term
              WHERE (term.observation_id, term.batch_id, term.person_key, term.organization_key) =
                    (mandate.id, senate.id, actor.source_entity_id, chamber.source_entity_id)
          )
      )
), backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id, actor_key,
           1, state, 'senate_biography_mandates'
    FROM legacy_proofs
    RETURNING claim_observation_id, decision_observation_id, claimant_id, subject_id, rule_version, state, evaluated_at, method
), transitions AS (
    INSERT INTO knowledge.identity_resolution_transition (
        claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
    )
    SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
    FROM backfilled
    RETURNING id, claim_observation_id, decision_observation_id
), recorded_proofs AS (
    INSERT INTO knowledge.senate_biography_decision_evidence (
        transition_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
        senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
        first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids
    )
    SELECT transition.id, proof.senate_batch_id, proof.biography_batch_id, proof.canonical_observation_id, proof.alias_observation_id,
           proof.senate_organization_observation_id, proof.biography_organization_observation_id, proof.biography_position_observation_id,
           proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids
    FROM legacy_proofs AS proof
    JOIN transitions AS transition
        ON (transition.claim_observation_id, transition.decision_observation_id) =
           (proof.canonical_observation_id, proof.alias_observation_id)
)
DELETE FROM knowledge.senate_biography_identity_link AS link
WHERE NOT EXISTS (
    SELECT FROM backfilled AS decision
    WHERE (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
          (link.canonical_observation_id, link.alias_observation_id, link.canonical_id, link.alias_id)
      AND decision.state = 'confirmed'
);

ALTER TABLE knowledge.senate_biography_identity_link
    ADD COLUMN rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    ADD COLUMN method text GENERATED ALWAYS AS ('senate_biography_mandates'::text) STORED NOT NULL,
    ADD FOREIGN KEY (canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method);

CREATE OR REPLACE VIEW read_model.senate_biography_identity_proof AS
SELECT link.canonical_id, link.alias_id, link.canonical_observation_id, link.alias_observation_id,
       link.biography_position_observation_id, link.first_mandate_observation_id, link.last_mandate_observation_id
FROM knowledge.senate_biography_identity_link AS link
JOIN ingestion.batch AS senate ON senate.id = link.senate_batch_id
JOIN ingestion.source AS active_senate ON (active_senate.key, active_senate.revision) = (senate.source, senate.revision)
JOIN knowledge.source_projection AS projected_senate ON (projected_senate.source, projected_senate.revision) = (senate.source, senate.revision)
JOIN ingestion.batch AS biography ON biography.id = link.biography_batch_id
JOIN ingestion.source AS active_biography ON (active_biography.key, active_biography.revision) = (biography.source, biography.revision)
JOIN knowledge.source_projection AS projected_biography
    ON (projected_biography.source, projected_biography.revision) = (biography.source, biography.revision)
JOIN ingestion.person_observation AS actor ON actor.observation_id = link.canonical_observation_id
JOIN knowledge.identity_candidate AS decision
    ON (decision.claim_observation_id, decision.decision_observation_id, decision.rule_version, decision.method,
        decision.claimant_id, decision.subject_id, decision.reference_id) =
       (link.canonical_observation_id, link.alias_observation_id, link.rule_version, link.method,
        link.canonical_id, link.alias_id, actor.source_entity_id)
JOIN LATERAL (
    SELECT event.id, event.current_state
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.claim_observation_id, event.decision_observation_id, event.rule_version, event.method) =
          (decision.claim_observation_id, decision.decision_observation_id, decision.rule_version, decision.method)
    ORDER BY event.id DESC LIMIT 1
) AS transition ON transition.current_state = 'confirmed'
JOIN knowledge.senate_biography_decision_evidence AS proof ON proof.transition_id = transition.id
    AND (proof.senate_batch_id, proof.biography_batch_id, proof.senate_organization_observation_id,
         proof.biography_organization_observation_id, proof.biography_position_observation_id,
         proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids) =
        (link.senate_batch_id, link.biography_batch_id, link.senate_organization_observation_id,
         link.biography_organization_observation_id, link.biography_position_observation_id,
         link.first_mandate_observation_id, link.last_mandate_observation_id, link.mandate_observation_ids)
WHERE decision.state = 'confirmed'
  AND read_model.senate_biography_proofs_are_public(actor.source_entity_id, link.mandate_observation_ids || ARRAY[
      link.canonical_observation_id, link.alias_observation_id, link.senate_organization_observation_id,
      link.biography_organization_observation_id, link.biography_position_observation_id
  ]);

DROP FUNCTION knowledge.refresh_senate_biography_identity_links() RESTRICT;
