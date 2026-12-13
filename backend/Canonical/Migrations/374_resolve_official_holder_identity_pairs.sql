SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

INSERT INTO knowledge.identity_resolution_rule (
    method, rule_version, claimant_competition, referenced_evidence_basis, unreferenced_evidence_basis
) VALUES ('official_holder_attestation', 1, 'all', 'official_holder_attestation', 'official_holder_attestation');

CREATE FUNCTION knowledge.validate_official_holder_endpoints() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.claimant_id >= NEW.subject_id OR EXISTS (
        SELECT FROM (VALUES (NEW.claim_observation_id, NEW.claimant_id),
                            (NEW.decision_observation_id, NEW.subject_id)) AS endpoint(observation_id, entity_id)
        WHERE NOT EXISTS (
            SELECT FROM knowledge.identity_evidence AS binding
            JOIN ingestion.person_observation AS person USING (observation_id)
            JOIN knowledge.identity AS identity ON identity.id = binding.entity_id
            WHERE (binding.observation_id, binding.entity_id) = (endpoint.observation_id, endpoint.entity_id)
              AND (identity.source, identity.kind, identity.source_entity_id) =
                  ('jorf', 'person', person.source_entity_id)
        )
    ) THEN
        RAISE EXCEPTION 'Invalid JORF person endpoints for official holder attestation' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER validate_official_holder_endpoints
BEFORE INSERT OR UPDATE OF method, claimant_id, subject_id, claim_observation_id, decision_observation_id
ON knowledge.identity_candidate
FOR EACH ROW WHEN (NEW.method = 'official_holder_attestation')
EXECUTE FUNCTION knowledge.validate_official_holder_endpoints();

CREATE TABLE knowledge.official_holder_decision_evidence (
    transition_id bigint NOT NULL,
    -- One official act can support one group, including across copies of its edition.
    group_key text NOT NULL,
    witness_observation_id bigint NOT NULL REFERENCES ingestion.official_holder_attestation (observation_id),
    canonical_observation_id bigint NOT NULL REFERENCES knowledge.identity_evidence (observation_id)
        REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES knowledge.identity_evidence (observation_id)
        REFERENCES ingestion.person_observation (observation_id),
    canonical_appointment_id bigint NOT NULL REFERENCES ingestion.nominal_decision_observation (observation_id),
    alias_appointment_id bigint NOT NULL REFERENCES ingestion.nominal_decision_observation (observation_id),
    canonical_role text NOT NULL,
    alias_role text NOT NULL,
    citation_locator text NOT NULL,
    method text GENERATED ALWAYS AS ('official_holder_attestation'::text) STORED NOT NULL,
    rule_version integer GENERATED ALWAYS AS (1) STORED NOT NULL,
    PRIMARY KEY (transition_id, group_key),
    FOREIGN KEY (transition_id, canonical_observation_id, alias_observation_id, rule_version, method)
        REFERENCES knowledge.identity_resolution_transition (id, claim_observation_id, decision_observation_id, rule_version, method)
);

CREATE FUNCTION knowledge.official_holder_role_key(role text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT btrim(regexp_replace(lower(translate(normalize($1), '’‐‑  ', '''--  ')), '[[:space:]]+', ' ', 'g'));
$$;

CREATE FUNCTION knowledge.official_holder_stock_change_pending(cited_text text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    WITH projected AS (
        SELECT coalesce((SELECT revision FROM knowledge.source_projection WHERE source = 'jorf'), 0) AS revision
    )
    SELECT EXISTS (
        SELECT FROM ingestion.batch AS stock CROSS JOIN projected
        WHERE (stock.source, stock.publication_scope, stock.publication_mode) = ('jorf', '', 'snapshot')
          AND stock.revision > projected.revision
    ) OR EXISTS (
        SELECT FROM ingestion.batch AS patch
        CROSS JOIN projected
        CROSS JOIN LATERAL (
            SELECT article_id FROM ingestion.nominal_article_scope
            WHERE (batch_id, text_id) = (patch.id, $1)
            OFFSET 0
        ) AS article
        WHERE (patch.source, patch.publication_scope, patch.publication_mode) = ('jorf', '', 'stock_articles')
          AND patch.revision > projected.revision
          AND NOT ingestion.jorf_article_has_later_daily_update($1, article.article_id, patch.edition_order)
    );
$$;

CREATE FUNCTION knowledge.official_holder_proof_item(
    group_key text, witness_id bigint, canonical_person bigint, alias_person bigint,
    canonical_appointment bigint, alias_appointment bigint, canonical_role text, alias_role text, citation_locator text
) RETURNS jsonb LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT jsonb_build_array($1, $2, $3, $4, $5, $6, $7, $8, $9);
$$;

CREATE FUNCTION knowledge.official_holder_attestation_match(witness_id bigint)
RETURNS TABLE (
    claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
    reference_id text, group_key text, witness_observation_id bigint, canonical_appointment_id bigint,
    alias_appointment_id bigint, canonical_role text, alias_role text, citation_locator text
)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    WITH witness AS MATERIALIZED (
        SELECT holder.*, replace(knowledge.official_holder_role_key(holder.authority_role),
                                 ', et auprès ', ' et auprès ') AS role
        FROM ingestion.official_holder_attestation AS holder
        JOIN ingestion.batch AS batch ON batch.id = holder.batch_id
        JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
        JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (batch.source, batch.revision)
        JOIN ingestion.public_observation_by_id(holder.observation_id) AS proof ON proof.assertion_kind = 'official_record'
        WHERE holder.observation_id = $1 AND (batch.source, batch.publication_scope) = ('jorf-attributions', '')
          AND batch.publication_mode = 'snapshot'
          -- Either a new stock or an article replacement can change the matching roles of a cited act.
          AND NOT EXISTS (
              SELECT FROM jsonb_to_recordset(holder.citations) AS citation("textId" text)
              WHERE knowledge.official_holder_stock_change_pending(citation."textId")
          )
    ), citations AS MATERIALIZED (
        SELECT witness.role AS authority, witness.text_id AS witness_text, witness.normalized_name, witness.signed_on,
               citation."textId" AS cited_text, citation."signedAt" AS cited_signature, citation.locator AS citation_locator
        FROM witness
        CROSS JOIN LATERAL jsonb_to_recordset(witness.citations) AS citation("textId" text, "signedAt" date, locator text)
    ), appointments AS MATERIALIZED (
        SELECT DISTINCT citation.authority, citation.witness_text, decision.subject_id,
               person.observation_id AS person_observation_id, decision.observation_id AS appointment_id,
               decision.text_id, decision.article_id, detail.extracted_role_title AS title, role.key AS role,
               split_part(role.key, ' auprès ', 1) AS grade, citation.citation_locator
        FROM citations AS citation
        CROSS JOIN LATERAL read_model.nominal_decisions_by_reference(citation.cited_text, citation.normalized_name) AS found
        JOIN LATERAL (
            SELECT decision.* FROM read_model.government_nominal_decision_proof AS decision
            WHERE decision.observation_id = found.observation_id AND decision.signed_on = citation.cited_signature
              AND decision.published_on <= citation.signed_on
            OFFSET 0
        ) AS decision ON true
        JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
        JOIN ingestion.batch AS appointment_edition ON appointment_edition.id = detail.batch_id
        JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
             (detail.batch_id, detail.person_key) AND person.normalized_name = citation.normalized_name
        JOIN knowledge.identity_evidence AS binding ON (binding.observation_id, binding.entity_id) =
             (person.observation_id, decision.subject_id)
        JOIN ingestion.public_observation_by_id(person.observation_id) AS endpoint ON true
        JOIN ingestion.public_observation_by_id(decision.observation_id) AS nomination ON nomination.assertion_kind = 'official_decision'
        CROSS JOIN LATERAL (VALUES (knowledge.official_holder_role_key(detail.extracted_role_title))) AS role(key)
        WHERE found.source = 'jorf' AND found.text_id = citation.cited_text AND found.article_id ~ '^JORFARTI[0-9]{12}$'
          AND position(' auprès ' IN role.key) > 1
          AND NOT ingestion.jorf_article_has_later_daily_update(
              found.text_id, found.article_id, coalesce(appointment_edition.edition_order, decision.published_on::timestamp))
    ), unique_roles AS MATERIALIZED (
        SELECT appointments.*, count(*) OVER (PARTITION BY text_id, role) AS competing_appointments
        FROM appointments
    ), pairs AS (
        SELECT first.subject_id < second.subject_id AS canonical_first, first.subject_id, second.subject_id AS counterpart,
               first.person_observation_id, second.person_observation_id AS counterpart_observation_id,
               first.appointment_id, second.appointment_id AS counterpart_appointment_id,
               first.title, second.title AS counterpart_title, first.text_id, first.witness_text, first.citation_locator,
               count(*) OVER () AS possibilities
        FROM unique_roles AS first
        JOIN unique_roles AS second USING (text_id, article_id, grade, citation_locator)
        WHERE first.subject_id <> second.subject_id AND first.role <> second.role
          AND first.competing_appointments = 1 AND second.competing_appointments = 1
          AND first.authority = first.role || ' et ' || substr(second.role, length(second.grade) + 2)
    )
    SELECT least(subject_id, counterpart), greatest(subject_id, counterpart),
           CASE WHEN canonical_first THEN person_observation_id ELSE counterpart_observation_id END,
           CASE WHEN canonical_first THEN counterpart_observation_id ELSE person_observation_id END,
           text_id, witness_text, $1,
           CASE WHEN canonical_first THEN appointment_id ELSE counterpart_appointment_id END,
           CASE WHEN canonical_first THEN counterpart_appointment_id ELSE appointment_id END,
           CASE WHEN canonical_first THEN title ELSE counterpart_title END,
           CASE WHEN canonical_first THEN counterpart_title ELSE title END,
           citation_locator
    FROM pairs
    WHERE possibilities = 1;
$$;

CREATE VIEW read_model.official_holder_current_proof_group AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id,
       candidate.claim_observation_id, candidate.decision_observation_id,
       candidate.reference_id, candidate.rule_version, candidate.method,
       proof.canonical_observation_id, proof.alias_observation_id,
       NULL::text AS provider_entity_id, proof.witness_observation_id,
       proof.canonical_appointment_id, proof.alias_appointment_id
FROM knowledge.identity_candidate AS candidate
CROSS JOIN LATERAL (
    SELECT transition.id, transition.current_state
    FROM knowledge.identity_resolution_transition AS transition
    WHERE (transition.method, transition.rule_version, transition.claim_observation_id, transition.decision_observation_id) =
          (candidate.method, candidate.rule_version, candidate.claim_observation_id, candidate.decision_observation_id)
    ORDER BY transition.id DESC LIMIT 1
) AS latest
JOIN knowledge.official_holder_decision_evidence AS proof ON proof.transition_id = latest.id
CROSS JOIN LATERAL knowledge.official_holder_attestation_match(proof.witness_observation_id) AS verified
WHERE (candidate.method, candidate.rule_version, candidate.state, latest.current_state) =
      ('official_holder_attestation', 1, 'confirmed', 'confirmed')
  AND (verified.claim_observation_id, verified.decision_observation_id, verified.canonical_appointment_id,
       verified.alias_appointment_id, verified.canonical_role, verified.alias_role, verified.citation_locator, verified.group_key) =
      (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_appointment_id,
       proof.alias_appointment_id, proof.canonical_role, proof.alias_role, proof.citation_locator, proof.group_key);

CREATE VIEW read_model.official_holder_identity_decision_proof AS
SELECT DISTINCT canonical_id, alias_id, claim_observation_id, decision_observation_id, reference_id,
       rule_version, method, canonical_observation_id, alias_observation_id, provider_entity_id
FROM read_model.official_holder_current_proof_group;

CREATE VIEW read_model.official_holder_publishable_proof_group AS
SELECT proof.* FROM read_model.official_holder_current_proof_group AS proof
WHERE NOT EXISTS (
    SELECT FROM knowledge.identity_publication_link AS prior
    CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(
        prior.canonical_id, prior.alias_id, true, ARRAY['official_holder_attestation']
    ) AS still_supported
    WHERE prior.method <> 'official_holder_attestation' AND (
        prior.alias_id = proof.canonical_id OR
        (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id)
    )
);

CREATE VIEW read_model.official_holder_identity_link_proof AS
SELECT DISTINCT canonical_id, alias_id, claim_observation_id, decision_observation_id, reference_id,
       rule_version, method, canonical_observation_id, alias_observation_id, provider_entity_id
FROM read_model.official_holder_publishable_proof_group;

CREATE VIEW read_model.official_holder_linked_decisions AS
SELECT DISTINCT proof.canonical_id, proof.alias_id, piece.observation_id AS decision_observation_id
FROM read_model.official_holder_publishable_proof_group AS proof
CROSS JOIN LATERAL (VALUES (proof.canonical_appointment_id), (proof.alias_appointment_id)) AS piece(observation_id);

INSERT INTO knowledge.identity_publication_proof_adapter (method, direct_rule_version, proof_view, neighbor_view, linked_decision_view)
VALUES ('official_holder_attestation', 1, 'read_model.official_holder_identity_link_proof',
        'read_model.official_holder_identity_decision_proof', 'read_model.official_holder_linked_decisions');

INSERT INTO knowledge.identity_decision_proof_adapter (method, rule_version, proof_view)
VALUES ('official_holder_attestation', 1, 'read_model.official_holder_identity_decision_proof');

ALTER VIEW read_model.identity_link_documentary_observation RENAME TO prior_identity_link_documentary_observation;

CREATE VIEW read_model.identity_link_documentary_observation AS
SELECT * FROM read_model.prior_identity_link_documentary_observation
UNION ALL
SELECT DISTINCT proof.canonical_id, proof.alias_id, proof.method, piece.ordinal, piece.kind, piece.observation_id
FROM read_model.official_holder_publishable_proof_group AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'appointment'::text, proof.canonical_appointment_id),
    (2, 'appointment', proof.alias_appointment_id),
    (3, 'official_holder_attestation', proof.witness_observation_id)
) AS piece(ordinal, kind, observation_id)
WHERE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id)
  AND read_model.identity_link_allows_publication(proof.canonical_id, proof.alias_id);

CREATE VIEW knowledge.identity_confirmation_official_holder_archive AS
SELECT proof.transition_id
FROM knowledge.identity_confirmation_audit_transition AS first
JOIN knowledge.official_holder_decision_evidence AS proof USING (transition_id)
WHERE (first.method, first.rule_version) = ('official_holder_attestation', 1)
GROUP BY proof.transition_id, first.proof_fingerprint
HAVING first.proof_fingerprint = knowledge.identity_proof_fingerprint(jsonb_agg(
    knowledge.official_holder_proof_item(proof.group_key, proof.witness_observation_id,
        proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_appointment_id,
        proof.alias_appointment_id, proof.canonical_role, proof.alias_role, proof.citation_locator)
    ORDER BY proof.group_key COLLATE "C"));

DO $migration$
BEGIN
    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_confirmation_matching_archive AS ' ||
        rtrim(pg_get_viewdef('knowledge.identity_confirmation_matching_archive'::regclass), E';\n\r\t ') ||
        $append$
        UNION ALL
        SELECT transition_id FROM knowledge.identity_confirmation_official_holder_archive
        $append$;

    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_observations AS ' ||
        rtrim(pg_get_viewdef('knowledge.identity_first_confirmation_observations'::regclass), E';\n\r\t ') ||
        $append$
        UNION ALL
        SELECT DISTINCT path.root_transition_id, input.observation_id
        FROM knowledge.identity_confirmation_official_holder_archive AS verified
        JOIN knowledge.identity_first_confirmation_proof_path AS path USING (transition_id)
        JOIN knowledge.official_holder_decision_evidence AS proof USING (transition_id)
        CROSS JOIN LATERAL unnest(ARRAY[proof.canonical_appointment_id, proof.alias_appointment_id,
                                       proof.witness_observation_id]) AS input(observation_id)
        $append$;
END
$migration$;

