SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

INSERT INTO knowledge.identity_resolution_rule (
    method, rule_version, claimant_competition, referenced_evidence_basis, unreferenced_evidence_basis
) VALUES ('reviewed_assembly_hearing_split', 1, 'matching_scope', 'reviewed_assembly_hearing_split', 'reviewed_assembly_hearing_split');

CREATE FUNCTION knowledge.assembly_hearing_split_successors(requested_report text, requested_roles bigint[])
RETURNS TABLE (parent_observation_id bigint, parent_key text, parent_person_key text,
               observation_id bigint, position_key text, person_key text, person_id uuid)
LANGUAGE sql STABLE SET jit = off AS $$
    WITH edition AS MATERIALIZED (
        SELECT batch.id, batch.source, batch.revision, report.id AS document_id, report.sha256
        FROM ingestion.source_scope AS accepted
        JOIN knowledge.scope_projection AS publication USING (source, scope, revision)
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
            (accepted.source, accepted.scope, accepted.revision)
        JOIN ingestion.document AS report ON (report.id, report.external_id) = (batch.document_id, accepted.scope)
        WHERE (accepted.source, accepted.scope) = ('assemblee-hearings', requested_report)
    ), successors AS MATERIALIZED (
        SELECT edition.*, successor.id AS observation_id, successor.external_id AS position_key,
               split_part(split_part(successor.locator, ' / organisme ', 1), ' / note ', 1) AS locator,
               parent_alias.external_id AS parent_key
        FROM edition
        CROSS JOIN LATERAL (
            SELECT child.id, child.external_id, child.locator
            FROM ingestion.observation AS child
            WHERE (child.batch_id, child.source_record_id) = (edition.id, requested_report)
              AND child.kind = 'position' AND (requested_roles IS NULL OR child.id = ANY(requested_roles))
            OFFSET 0
        ) AS successor
        CROSS JOIN LATERAL (
            SELECT alias.external_id FROM ingestion.observation_withdrawal_key AS alias
            WHERE alias.observation_id = successor.id AND alias.scope = 'observation' AND NOT alias.carry_forward
            OFFSET 0
        ) AS parent_alias
    ), reviewed AS MATERIALIZED (
        SELECT successor.*, parent.id AS parent_id
        FROM successors AS successor
        CROSS JOIN LATERAL (
            SELECT parent.id
            FROM ingestion.document AS historical_report
            JOIN ingestion.batch AS history ON (history.source, history.document_id, history.publication_scope) =
                (historical_report.source, historical_report.id, requested_report) AND history.revision < successor.revision
            JOIN ingestion.observation AS parent ON (parent.batch_id, parent.external_id, parent.source_record_id) =
                (history.id, successor.parent_key, requested_report)
            JOIN ingestion.observation_withdrawal_key AS marker ON (marker.observation_id, marker.scope, marker.external_id) =
                (parent.id, 'observation', 'assembly-hearing-split:' || successor.sha256 || ':' || successor.position_key)
                AND NOT marker.carry_forward
            WHERE (historical_report.source, historical_report.external_id, historical_report.sha256) =
                (successor.source, requested_report, successor.sha256)
              AND (parent.kind, parent.visibility) = ('position', 'public')
              AND split_part(split_part(parent.locator, ' / organisme ', 1), ' / note ', 1) = successor.locator
              -- The historical role can be editorially retired. Other withdrawals still apply.
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawn_document AS withdrawn
                  WHERE (withdrawn.source, withdrawn.id) = (successor.source, historical_report.id) OFFSET 0
              )
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation_withdrawal_key AS alias
                  JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
                      (successor.source, alias.scope, alias.external_id)
                  WHERE alias.observation_id = parent.id
                    AND (alias.scope, alias.external_id) <>
                        ('observation', 'assembly-hearing-retirement:' || successor.sha256 || ':' || parent.external_id)
              )
            OFFSET 0
        ) AS parent
    )
    SELECT reviewed.parent_id, reviewed.parent_key, former_role.person_key,
           reviewed.observation_id, reviewed.position_key, role.person_key, projected.person_id
    FROM reviewed
    JOIN ingestion.position_observation AS former_role ON former_role.observation_id = reviewed.parent_id
    JOIN ingestion.position_observation AS role ON role.observation_id = reviewed.observation_id
    JOIN read_model.projected_position AS projected
      ON (projected.observation_id, projected.source, projected.revision, projected.document_id) =
         (reviewed.observation_id, reviewed.source, reviewed.revision, reviewed.document_id)
    WHERE read_model.career_position_is_public(reviewed.observation_id);
$$;

CREATE FUNCTION knowledge.assembly_hearing_split_has_competing_anchor(anchor_id uuid, member_id uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS prior
        WHERE prior.method <> 'reviewed_assembly_hearing_split' AND (
            prior.alias_id = anchor_id OR (prior.alias_id = member_id AND prior.canonical_id <> anchor_id)
        )
    );
$$;

CREATE VIEW read_model.reviewed_assembly_hearing_decision_proof AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.claim_observation_id, decision.decision_observation_id,
       decision.reference_id, decision.rule_version, decision.method,
       decision.claim_observation_id AS canonical_observation_id,
       decision.decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate AS decision
JOIN ingestion.observation AS claim ON claim.id = decision.claim_observation_id
JOIN ingestion.batch AS edition ON edition.id = claim.batch_id AND edition.source = 'assemblee-hearings'
WHERE (decision.method, decision.rule_version, decision.state) = ('reviewed_assembly_hearing_split', 1, 'confirmed')
  AND EXISTS (
      SELECT FROM knowledge.assembly_hearing_split_successors(edition.publication_scope,
          ARRAY[decision.claim_observation_id, decision.decision_observation_id]) AS proof
      WHERE proof.parent_key = decision.reference_id AND (proof.observation_id, proof.person_id) IN (
          (decision.claim_observation_id, decision.claimant_id), (decision.decision_observation_id, decision.subject_id)
      )
      GROUP BY proof.parent_observation_id HAVING count(DISTINCT proof.observation_id) = 2
  );

CREATE VIEW read_model.reviewed_assembly_hearing_identity_proof AS
SELECT proof.* FROM read_model.reviewed_assembly_hearing_decision_proof AS proof
WHERE NOT knowledge.assembly_hearing_split_has_competing_anchor(proof.canonical_id, proof.alias_id);

INSERT INTO knowledge.identity_publication_proof_adapter (method, direct_rule_version, proof_view, neighbor_view)
VALUES ('reviewed_assembly_hearing_split', 1, 'read_model.reviewed_assembly_hearing_identity_proof',
        'read_model.reviewed_assembly_hearing_identity_proof');

INSERT INTO knowledge.identity_decision_proof_adapter (method, rule_version, proof_view)
VALUES ('reviewed_assembly_hearing_split', 1, 'read_model.reviewed_assembly_hearing_decision_proof');
