-- A register adapter may attest the complete succession of a chamber's terms.
-- The released export has retained rejected terms since mandates-v2.
UPDATE ingestion.organization_observation chamber SET registry_authority = true
FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
WHERE chamber.batch_id = b.id AND b.source = 'senat'
  AND chamber.source_entity_id = 'senat:org:senat' AND chamber.organization_kind = 'parliamentary_chamber'
  AND d.version IN ('export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3', 'export_sens.sql:mandates-v4');

-- A summary is typed by the adapter that verified its source. Its bounds describe
-- the first and last terms. They do not assert continuous exercise or a new term.
CREATE INDEX mandate_summary_positions ON ingestion.position_observation (batch_id, person_key)
WHERE position_kind = 'parliamentary_mandate_summary';
CREATE INDEX chamber_registers ON ingestion.organization_observation (batch_id, source_entity_id)
WHERE registry_authority AND organization_kind = 'parliamentary_chamber';

CREATE VIEW ingestion.mandate_summary_input AS
SELECT role.observation_id, role.batch_id, role.person_key, role.organization_key,
       holder.observation_id AS holder_id, employer.observation_id AS employer_id,
       holder.normalized_name AS name, holder.given_name, holder.family_name, employer.display_name AS chamber,
       role.position_kind, role.effective_from, role.effective_to, role.effective_from_precision, role.effective_to_precision,
       role.temporal_status, role.temporal_conflict, role.position_kind = 'parliamentary_mandate_summary' AS summary
FROM ingestion.position_observation role
JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (role.batch_id, role.organization_key)
JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (role.batch_id, role.person_key)
WHERE employer.sector = 'public' AND (
    (role.position_kind = 'parliamentary_mandate_summary' AND employer.organization_kind = 'documented_organization')
    OR (role.position_kind = 'parliamentary_mandate' AND employer.organization_kind = 'parliamentary_chamber' AND employer.registry_authority)
);

CREATE VIEW ingestion.mandate_summary_dependency AS
SELECT DISTINCT dependency.id AS observation_id, input.batch_id, input.name
FROM ingestion.mandate_summary_input input
CROSS JOIN LATERAL (VALUES (input.observation_id), (input.holder_id), (input.employer_id)) dependency(id);

-- The register's former rows may still identify a withdrawn or rejected
-- term. Limit this lookup to the same holder, register and chamber. An
-- explicit correction of a rejected term is eligible in the new edition.
CREATE INDEX mandate_register_holder ON ingestion.position_observation (person_key, batch_id)
WHERE position_kind = 'parliamentary_mandate';

CREATE FUNCTION ingestion.mandate_summary_withdrawn(holder bigint, employer bigint, register boolean)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.person_observation current_holder
        JOIN ingestion.batch current_batch ON current_batch.id = current_holder.batch_id
        JOIN ingestion.withdrawal w ON w.source = current_batch.source AND w.scope = 'observation'
        WHERE current_holder.observation_id = holder AND w.external_id = 'canonical:person:' || current_holder.source_entity_id
    ) OR (register AND EXISTS (
        SELECT FROM ingestion.person_observation current_holder
        JOIN ingestion.organization_observation current_employer ON current_employer.observation_id = employer
            AND current_employer.batch_id = current_holder.batch_id
        JOIN ingestion.batch current_batch ON current_batch.id = current_holder.batch_id
        JOIN ingestion.mandate_summary_input older ON NOT older.summary
            AND older.person_key = current_holder.source_entity_id AND older.organization_key = current_employer.source_entity_id
            AND older.name = current_holder.normalized_name
            AND lower(normalize(btrim(older.given_name))) = lower(normalize(btrim(current_holder.given_name)))
            AND lower(normalize(btrim(older.family_name))) = lower(normalize(btrim(current_holder.family_name)))
        JOIN ingestion.batch old_batch ON old_batch.id = older.batch_id AND old_batch.source = current_batch.source
        JOIN ingestion.observation old_proof ON old_proof.id = older.observation_id
        WHERE current_holder.observation_id = holder AND (
            EXISTS (SELECT FROM ingestion.withdrawal w WHERE w.source = old_batch.source AND w.scope = 'observation'
                AND (w.external_id IN (old_proof.external_id, old_proof.source_record_id)
                     OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key k WHERE k.observation_id = older.observation_id
                                AND (k.scope, k.external_id) = (w.scope, w.external_id))))
            OR ((older.temporal_conflict OR old_proof.visibility <> 'public') AND NOT EXISTS (
                SELECT FROM ingestion.observation correction
                JOIN ingestion.position_observation term ON term.observation_id = correction.id
                WHERE correction.batch_id = current_batch.id AND correction.external_id = old_proof.external_id
                  AND term.person_key = current_holder.source_entity_id AND term.organization_key = current_employer.source_entity_id
                  AND NOT term.temporal_conflict AND correction.visibility = 'public'
            ))
        )
    ));
$$;

-- Store the immutable documentary observations used by the decision. A new
-- accepted edition supplies new keys, including its whole succession of terms.
CREATE TABLE knowledge.mandate_summary_support (
    claim_observation_id bigint NOT NULL REFERENCES ingestion.position_observation(observation_id),
    decision_observation_id bigint NOT NULL REFERENCES ingestion.position_observation(observation_id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation(observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation(observation_id),
    register_organization_id bigint NOT NULL REFERENCES ingestion.organization_observation(observation_id),
    summary_organization_id bigint NOT NULL REFERENCES ingestion.organization_observation(observation_id),
    support_ids bigint[] NOT NULL CHECK (cardinality(support_ids) >= 4),
    PRIMARY KEY (claim_observation_id, decision_observation_id),
    CHECK (claim_observation_id = ANY(support_ids) AND decision_observation_id = ANY(support_ids)
           AND register_organization_id = ANY(support_ids) AND summary_organization_id = ANY(support_ids))
);

CREATE INDEX mandate_summary_decisions ON knowledge.identity_candidate(competition_scope)
WHERE method = 'mandate_summary' AND rule_version = 1;

-- Publication only validates the stored decision's own pieces and rights.
-- It never consults the restricted HTML profession or index.
CREATE VIEW read_model.mandate_summary_identity_link_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id, d.decision_observation_id,
       NULL::text AS reference_id, d.rule_version, d.method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
JOIN knowledge.mandate_summary_support proof USING (claim_observation_id, decision_observation_id)
WHERE (d.method, d.rule_version, d.state) = ('mandate_summary', 1, 'confirmed')
  AND NOT EXISTS (
      SELECT FROM unnest(proof.support_ids || ARRAY[proof.canonical_observation_id, proof.alias_observation_id]) piece(id)
      WHERE NOT read_model.observation_is_published(piece.id)
  )
  AND NOT ingestion.mandate_summary_withdrawn(proof.canonical_observation_id, proof.register_organization_id, true)
  AND NOT ingestion.mandate_summary_withdrawn(proof.alias_observation_id, proof.summary_organization_id, false);

CREATE VIEW knowledge.mandate_summary_members AS
SELECT claimant_id AS canonical_id, subject_id AS alias_id FROM knowledge.identity_candidate
WHERE (method, rule_version, state) = ('mandate_summary', 1, 'confirmed');
CREATE VIEW knowledge.mandate_summary_history AS
SELECT rule_version, claim_observation_id, decision_observation_id, subject_id, subject_id AS alias_id
FROM knowledge.identity_candidate WHERE method = 'mandate_summary';

DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        INSERT INTO knowledge.identity_resolution_rule (method, rule_version, claimant_competition, require_distinct_documents)
        VALUES ('mandate_summary', 1, 'matching_scope', true) ON CONFLICT DO NOTHING;
        INSERT INTO knowledge.identity_publication_proof_adapter (method, proof_view, neighbor_view, members_view, member_history_view)
        VALUES ('mandate_summary', 'read_model.mandate_summary_identity_link_evidence', 'read_model.mandate_summary_identity_link_evidence',
                'knowledge.mandate_summary_members', 'knowledge.mandate_summary_history') ON CONFLICT DO NOTHING;
    ELSE
        EXECUTE format('CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS SELECT * FROM (%s) old
            UNION SELECT alias_id FROM knowledge.mandate_summary_members',
            rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass), E'; \n'));
    END IF;
END;
$$;

CREATE VIEW read_model.mandate_summary_identity AS
SELECT proof.* FROM read_model.mandate_summary_identity_link_evidence proof
WHERE read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id)
  AND NOT EXISTS (
      SELECT FROM (SELECT * FROM read_model.established_person_link
                   UNION ALL SELECT canonical_id, alias_id FROM read_model.holder_identity
                   UNION ALL SELECT canonical_id, alias_id FROM read_model.territorial_mandate_identity) prior
      WHERE prior.alias_id = proof.canonical_id OR (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id)
  );

DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.current_person_link AS SELECT * FROM (%s) old
        UNION ALL SELECT canonical_id, alias_id FROM read_model.mandate_summary_identity',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
    EXECUTE format('CREATE OR REPLACE VIEW read_model.search_alias AS SELECT * FROM (%s) old
        UNION SELECT alias_id, canonical_id FROM read_model.mandate_summary_identity',
        rtrim(pg_get_viewdef('read_model.search_alias'::regclass), E'; \n'));
END;
$$;

CREATE FUNCTION read_model.mandate_summary_pieces(canonical uuid, alias uuid)
RETURNS TABLE(observation_id bigint, ordinal bigint) LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT piece.id, piece.ordinality FROM read_model.mandate_summary_identity link
    JOIN knowledge.mandate_summary_support proof USING (claim_observation_id, decision_observation_id)
    CROSS JOIN LATERAL unnest(proof.support_ids) WITH ORDINALITY AS piece(id, ordinality)
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias)
$$;

CREATE VIEW ingestion.current_biography_senate_check AS
SELECT checked.* FROM ingestion.biography_senate_check checked
WHERE read_model.observation_is_published(checked.actor_observation_id)
  AND (checked.profile_document_id IS NULL OR NOT EXISTS (
      SELECT FROM ingestion.withdrawn_document hidden WHERE hidden.id = checked.profile_document_id));
