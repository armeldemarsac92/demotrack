-- Keep V's pending work, its attempts and its completed and failed requests.
CREATE TABLE IF NOT EXISTS knowledge.nominal_evidence_recheck (
    claimant_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    completed_at timestamptz,
    failed_at timestamptz,
    CHECK (completed_at IS NULL OR failed_at IS NULL)
);

CREATE TABLE IF NOT EXISTS knowledge.named_document_citation_recheck (
    scope text PRIMARY KEY CHECK (scope <> ''),
    changed_peers uuid[] NOT NULL DEFAULT '{}',
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    failed_at timestamptz
);

-- A publication may be scoped by the adapter or consist of an entire batch.
-- An unscoped publication keeps its own key across retries and withdrawal.
CREATE VIEW knowledge.citation_review_batch AS
    SELECT b.id AS batch_id, b.source,
           coalesce(nullif(b.publication_scope, ''), 'batch:' || b.id::text) AS scope
    FROM ingestion.batch b
    WHERE EXISTS (SELECT FROM ingestion.named_act a WHERE a.batch_id = b.id)
       OR EXISTS (SELECT FROM ingestion.act_registration r WHERE r.batch_id = b.id);

INSERT INTO knowledge.named_document_citation_recheck (scope)
SELECT DISTINCT b.scope FROM knowledge.citation_review_batch b
JOIN ingestion.named_act a USING (batch_id)
WHERE cardinality(a.cited_acts) > 0
ON CONFLICT DO NOTHING;

-- A review records the evidence considered. It grants no publication rights.
CREATE TABLE knowledge.appointment_evidence_review (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    claim_observation_id bigint REFERENCES ingestion.observation (id),
    basis text NOT NULL,
    outcome text NOT NULL,
    checked_at timestamptz NOT NULL DEFAULT statement_timestamp()
);
CREATE INDEX appointment_evidence_by_holder ON knowledge.appointment_evidence_review (claimant_id, id DESC);

-- The old register can include a citation for which there is no typed
-- assignment, or a dated claim with no citation. Retain both distinctions.
CREATE VIEW knowledge.registered_appointment_claim AS
    SELECT NULL::uuid AS claimant_id, NULL::bigint AS observation_id, NULL::text AS reference_id,
           NULL::text AS normalized_name, NULL::date AS starts_on
    WHERE false;

DO $archive$
BEGIN
    IF to_regclass('knowledge.identity_reference_claim') IS NOT NULL THEN
        CREATE OR REPLACE VIEW knowledge.registered_appointment_claim AS
        SELECT claimant_id, observation_id, reference_id, normalized_name, NULL::date AS starts_on
        FROM knowledge.identity_reference_claim
        UNION ALL
        SELECT claimant_id, observation_id, NULL::text, normalized_name, starts_on
        FROM knowledge.dated_appointment_claim;
    END IF;
END;
$archive$;

CREATE VIEW knowledge.appointment_review_input AS
    SELECT position.person_id AS claimant_id, position.observation_id
    FROM ingestion.assignment_proof proof
    JOIN knowledge.position position USING (observation_id)
    UNION
    SELECT claimant_id, observation_id FROM knowledge.registered_appointment_claim
    UNION
    SELECT claimant_id, claim_observation_id FROM knowledge.identity_candidate WHERE method = 'nominal_document';

-- Article and whole-act references remain distinct. Both the reservation
-- of work and the later proof lookup use the same exact citation keys.
CREATE INDEX nominal_proof_compound_reference
    ON ingestion.nominal_decision_observation ((text_id || '#' || article_id))
    WHERE article_id <> '';
CREATE VIEW knowledge.appointment_reference AS
    SELECT observation_id, text_id AS reference_id, batch_id FROM ingestion.nominal_decision_observation
    UNION ALL SELECT observation_id, article_id, batch_id FROM ingestion.nominal_decision_observation
              WHERE article_id <> ''
    UNION ALL SELECT observation_id, text_id || '#' || article_id, batch_id FROM ingestion.nominal_decision_observation
              WHERE article_id <> '';

CREATE VIEW knowledge.appointment_claim_reference AS
    SELECT claimant_id, observation_id, reference_id FROM knowledge.registered_appointment_claim
    WHERE reference_id IS NOT NULL
    UNION ALL
    SELECT role.person_id, role.observation_id, unnest(proof.refs)
    FROM knowledge.position role JOIN ingestion.assignment_proof proof USING (observation_id);

-- Keep historical dependencies discoverable when the active proof has
-- disappeared. Visibility and admissibility are checked by the reader.
CREATE VIEW knowledge.archived_appointment_witness AS
    SELECT NULL::uuid AS claimant_id, NULL::bigint AS observation_id WHERE false;
DO $witnesses$
BEGIN
    IF to_regclass('knowledge.nominal_cabinet_decision_evidence') IS NULL THEN RETURN; END IF;
    CREATE OR REPLACE VIEW knowledge.archived_appointment_witness AS
        SELECT evidence.claimant_id, witness.observation_id
        FROM knowledge.nominal_cabinet_decision_evidence cabinet
        JOIN knowledge.identity_resolution_transition change ON change.id = cabinet.transition_id
        JOIN knowledge.identity_candidate evidence USING (method, rule_version, claim_observation_id, decision_observation_id)
        CROSS JOIN LATERAL unnest(ARRAY[cabinet.hatvp_person_observation_id, cabinet.hatvp_cabinet_observation_id,
                cabinet.jorf_person_observation_id, cabinet.catalogue_observation_id]) witness(observation_id);
END;
$witnesses$;

CREATE VIEW knowledge.appointment_review_dependency AS
    SELECT claimant_id, observation_id FROM knowledge.appointment_review_input
    UNION ALL
    SELECT claimant_id, decision_observation_id FROM knowledge.identity_candidate WHERE method = 'nominal_document'
    UNION ALL
    SELECT claimant_id, observation_id FROM knowledge.archived_appointment_witness;

INSERT INTO knowledge.nominal_evidence_recheck (claimant_id)
SELECT DISTINCT claimant_id FROM knowledge.appointment_review_input
ON CONFLICT DO NOTHING;

-- V stored four extra witnesses for an independently attested cabinet
-- appointment. Resolve those exact observations under current publication
-- rights, without turning a matching name or a prior rejection into proof.
CREATE VIEW knowledge.registered_appointment_proof AS
    SELECT NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id
    WHERE false;

DO $archive$
BEGIN
    IF to_regclass('knowledge.nominal_cabinet_decision_evidence') IS NULL THEN
        RETURN;
    END IF;
    CREATE OR REPLACE VIEW knowledge.registered_appointment_proof AS
    SELECT pair.claim_observation_id, pair.decision_observation_id
    FROM knowledge.reconcilable_signed_cabinet_appointment pair
    CROSS JOIN LATERAL knowledge.identity_latest_transition(
        pair.method, pair.rule_version, pair.claim_observation_id, pair.decision_observation_id) latest
    JOIN knowledge.nominal_cabinet_decision_evidence evidence ON evidence.transition_id = latest.id
    JOIN ingestion.position_observation role ON role.observation_id = pair.claim_observation_id
    JOIN ingestion.observation observation ON observation.id = role.observation_id
    JOIN ingestion.batch edition ON edition.id = role.batch_id
    JOIN ingestion.person_observation holder ON holder.observation_id = evidence.hatvp_person_observation_id
        AND (holder.batch_id, holder.source_entity_id) = (role.batch_id, role.person_key)
    JOIN ingestion.organization_observation cabinet ON cabinet.observation_id = evidence.hatvp_cabinet_observation_id
        AND (cabinet.batch_id, cabinet.source_entity_id) = (role.batch_id, role.organization_key)
    JOIN ingestion.nominal_decision_observation decision ON decision.observation_id = pair.decision_observation_id
    JOIN ingestion.person_observation appointed ON appointed.observation_id = evidence.jorf_person_observation_id
    JOIN ingestion.batch publication ON publication.id = decision.batch_id
    WHERE latest.current_state = pair.state AND latest.proof_fingerprint = knowledge.nominal_cabinet_proof_fingerprint(
        pair.claim_observation_id, pair.decision_observation_id,
        holder.observation_id, cabinet.observation_id, appointed.observation_id, evidence.catalogue_observation_id)
      AND CASE WHEN publication.publication_scope = '' THEN EXISTS (
              SELECT FROM read_model.projected_identity person WHERE person.entity_id = pair.subject_id
                AND person.observation_id = appointed.observation_id)
          ELSE (appointed.batch_id, appointed.source_entity_id) = (decision.batch_id, decision.person_key) END
      AND read_model.signed_cabinet_appointment_proof_is_current(pair.claim_observation_id,
          pair.decision_observation_id, pair.claimant_id, pair.subject_id, pair.normalized_name, pair.effective_on)
      AND evidence.catalogue_observation_id = (
          SELECT min(id) FROM ingestion.mobility_opinion_catalogue_witnesses(
              edition.publication_scope, edition.document_id, edition.revision, observation.observed_on) witness(id)
          HAVING count(*) = 1)
      AND NOT EXISTS (
          SELECT FROM unnest(ARRAY[holder.observation_id, cabinet.observation_id, appointed.observation_id,
              evidence.catalogue_observation_id]) witness(id)
          WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(witness.id))
      );
END;
$archive$;
