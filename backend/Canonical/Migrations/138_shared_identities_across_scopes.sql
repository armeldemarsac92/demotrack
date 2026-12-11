CREATE OR REPLACE VIEW ingestion.public_observation AS
SELECT id, batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references
FROM ingestion.observation_visible_at_source AS observation
WHERE CASE WHEN observation.batch_source = 'hatvp-mobility-opinions'
           THEN ingestion.mobility_opinion_scope_is_public(
               observation.publication_scope, observation.document_id, observation.revision, observation.observed_on)
           ELSE true END
  AND (observation.publication_scope = '' OR NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id = observation.id
  ));

CREATE FUNCTION read_model.batch_identity_is_public(entity_key uuid, batch_key uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.identity_evidence AS binding
        JOIN ingestion.public_observation AS proof ON proof.id = binding.observation_id
        WHERE binding.entity_id = entity_key AND proof.batch_id = batch_key
    );
$$;

CREATE FUNCTION read_model.batch_endpoint_proofs_are_public(batch_key uuid, scope_key text, endpoints uuid[])
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT CASE WHEN scope_key <> '' THEN NOT EXISTS (
        SELECT FROM unnest(endpoints) AS endpoint(id)
        WHERE endpoint.id IS NOT NULL AND NOT read_model.batch_identity_is_public(endpoint.id, batch_key)
    ) ELSE NOT EXISTS (
        SELECT FROM read_model.projected_identity AS present
        JOIN ingestion.batch AS origin ON (origin.source, origin.revision) = (present.source, present.revision)
        WHERE present.entity_id = ANY(endpoints) AND origin.publication_scope <> ''
          AND NOT read_model.batch_identity_is_public(present.entity_id, batch_key)
    ) END;
$$;

CREATE FUNCTION read_model.refresh_scoped_identity_representatives(entities uuid[])
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    PERFORM FROM knowledge.identity WHERE id = ANY(entities) ORDER BY id FOR NO KEY UPDATE;

    WITH selected AS MATERIALIZED (
        SELECT DISTINCT ON (binding.entity_id)
               binding.entity_id, detail.kind, btrim(detail.display_name) AS display_name, detail.normalized_name,
               proof.id AS observation_id, proof.source_record_id, proof.external_id, batch.source, detail.source_entity_id,
               batch.revision, document.id AS document_id, document.external_id AS document_key
        FROM knowledge.identity_evidence AS binding
        JOIN knowledge.identity_observation AS detail ON detail.observation_id = binding.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        JOIN ingestion.observation_visible_at_source AS proof ON (proof.id, proof.batch_id) = (binding.observation_id, batch.id)
        WHERE binding.entity_id = ANY(entities) AND batch.publication_scope <> ''
          AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          AND NOT EXISTS (
              SELECT FROM ingestion.observation_document AS linked
              JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
              WHERE linked.observation_id = proof.id
          )
        -- Prefer public proofs. A locally valid edition can become readable again when its catalogue catches up.
        ORDER BY binding.entity_id, EXISTS (SELECT FROM ingestion.public_observation WHERE id = proof.id) DESC,
                 batch.revision DESC, proof.id DESC
    ), removed AS (
        DELETE FROM read_model.projected_identity AS present
        USING ingestion.batch AS batch
        WHERE present.entity_id = ANY(entities) AND (batch.source, batch.revision) = (present.source, present.revision)
          AND batch.publication_scope <> '' AND NOT EXISTS (SELECT FROM selected WHERE entity_id = present.entity_id)
    )
    INSERT INTO read_model.projected_identity AS present
        (entity_id, kind, display_name, normalized_name, observation_id, source_record_id, external_id,
         source, source_entity_id, revision, document_id, document_key)
    SELECT * FROM selected
    ON CONFLICT (entity_id) DO UPDATE
    SET display_name = EXCLUDED.display_name, normalized_name = EXCLUDED.normalized_name,
        observation_id = EXCLUDED.observation_id, source_record_id = EXCLUDED.source_record_id,
        external_id = EXCLUDED.external_id, revision = EXCLUDED.revision,
        document_id = EXCLUDED.document_id, document_key = EXCLUDED.document_key
    WHERE present.observation_id <> EXCLUDED.observation_id AND (
        EXISTS (
            SELECT FROM ingestion.batch AS batch
            WHERE (batch.source, batch.revision) = (present.source, present.revision) AND batch.publication_scope <> ''
        ) OR NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = present.observation_id)
    );
END;
$$;

CREATE FUNCTION read_model.refresh_scoped_identity_projection(source_key text, scope_key text, previous_revision bigint DEFAULT 0)
RETURNS void LANGUAGE sql AS $$
    WITH revisions AS (
        SELECT revision FROM knowledge.scope_projection WHERE (source, scope) = (source_key, scope_key)
        UNION ALL
        SELECT revision FROM knowledge.source_projection WHERE source = source_key AND scope_key = ''
        UNION ALL
        SELECT previous_revision WHERE previous_revision > 0
    )
    SELECT read_model.refresh_scoped_identity_representatives(ARRAY(
        SELECT DISTINCT binding.entity_id
        FROM revisions
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (source_key, revisions.revision)
        JOIN knowledge.identity_observation AS detail ON detail.batch_id = batch.id
        JOIN knowledge.identity_evidence AS binding ON binding.observation_id = detail.observation_id
        WHERE batch.publication_scope = scope_key
    ));
$$;

CREATE OR REPLACE FUNCTION read_model.graph_edge_is_public(edge read_model.graph_edge) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT
AS $$
BEGIN
    IF (edge).relationship_type = 'EMPLOYED_BY' THEN
        RETURN (edge).assertion_kind = 'official_record' AND EXISTS (
            SELECT FROM (
                SELECT observation_id FROM ingestion.public_parliamentary_collaboration AS role
                WHERE role.observation_id = (edge).observation_id
                  AND (role.person_id, role.employer_person_id) = ((edge).from_id, (edge).to_id)
                  AND (role.source, role.revision, role.document_id) = ((edge).source, (edge).revision, (edge).document_id)
                LIMIT 1
            ) AS collaboration
        );
    END IF;

    -- The fact and endpoints have exact proofs in the same edition. Check the
    -- latest acceptance here so superseded editions disappear before projection.
    RETURN EXISTS (
        SELECT
        FROM ingestion.batch AS batch
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation AS proof
            WHERE (proof.id, proof.batch_id, proof.kind) = ((edge).observation_id, batch.id, (edge).fact_kind)
            LIMIT 1
        ) AS fact
        WHERE (batch.source, batch.revision, batch.document_id) = ((edge).source, (edge).revision, (edge).document_id)
          AND CASE WHEN batch.publication_scope <> '' THEN
              read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          ELSE read_model.source_edition_is_current(batch.source, batch.revision) END
          AND CASE WHEN batch.publication_scope <> '' THEN
              (edge).from_id <> (edge).to_id
              AND read_model.batch_identity_is_public((edge).from_id, batch.id)
              AND read_model.batch_identity_is_public((edge).to_id, batch.id)
          ELSE 2 = (
              SELECT count(*)
              FROM read_model.projected_identity AS identity
              CROSS JOIN LATERAL (
                  SELECT 1 FROM ingestion.public_observation AS proof
                  WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id) =
                      (identity.observation_id, batch.id, identity.kind, identity.external_id)
                  LIMIT 1
              ) AS visible
              WHERE identity.entity_id IN ((edge).from_id, (edge).to_id)
                AND (identity.source, identity.revision, identity.document_id) =
                    (batch.source, batch.revision, batch.document_id)
          ) END
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.position_source_proofs_are_public(entry read_model.projected_position, kind text)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF EXISTS (
        SELECT FROM ingestion.batch AS batch
        WHERE (batch.source, batch.revision) = (entry.source, entry.revision)
          AND NOT (
              (batch.publication_scope = '' OR read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision))
              AND read_model.batch_endpoint_proofs_are_public(batch.id, batch.publication_scope,
                    ARRAY[entry.person_id, entry.organization_id, entry.employer_person_id])
          )
    ) THEN
        RETURN false;
    END IF;
    IF entry.employer_person_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM read_model.identity WHERE entity_id = entry.employer_person_id
    ) THEN
        RETURN false;
    END IF;
    IF entry.employer_position_observation_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM ingestion.public_observation WHERE id = entry.employer_position_observation_id
    ) THEN
        RETURN false;
    END IF;
    IF kind = 'parliamentary_collaboration' AND entry.source = 'assemblee' THEN
        RETURN EXISTS (
            SELECT FROM ingestion.public_parliamentary_collaboration WHERE observation_id = entry.observation_id
        );
    END IF;
    RETURN true;
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_document_proof AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       source_record_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.batch AS batch
    WHERE (batch.source, batch.revision) = (projected.source, projected.revision) AND batch.publication_scope <> ''
      AND NOT (read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
               AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = projected.observation_id))
) AND (projected.source NOT IN ('jorf', 'hatvp-mobility-opinions') OR EXISTS (
    SELECT FROM ingestion.public_observation AS evidence WHERE evidence.id = projected.observation_id
)) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);

CREATE OR REPLACE VIEW read_model.relationship AS
SELECT projected.observation_id, projected.subject_id, projected.object_id,
       detail.relationship_type, observation.observed_on,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references
FROM read_model.projected_relationship AS projected
JOIN ingestion.relationship_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS subject ON subject.entity_id = projected.subject_id
JOIN read_model.identity AS object ON object.entity_id = projected.object_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.batch AS batch
    WHERE (batch.source, batch.revision) = (projected.source, projected.revision)
      AND NOT (
          (batch.publication_scope = '' OR (
              read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = projected.observation_id)
          ))
          AND read_model.batch_endpoint_proofs_are_public(batch.id, batch.publication_scope,
                ARRAY[projected.subject_id, projected.object_id])
      )
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = projected.document_id
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
);

-- A claim keeps the spelling and organization observed with that exact assignment.
CREATE VIEW read_model.position_documentary_names AS
SELECT assignment.observation_id,
       CASE WHEN edition.publication_scope = '' THEN person.display_name
            ELSE nullif(btrim(concat_ws(' ', local_person.given_name, local_person.family_name)), '') END AS person_name,
       CASE WHEN edition.publication_scope = '' THEN person.normalized_name ELSE local_person.normalized_name END AS normalized_name,
       CASE WHEN edition.publication_scope = '' THEN organization.display_name
            ELSE btrim(local_organization.display_name) END AS organization_name
FROM read_model.projected_position AS assignment
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN ingestion.batch AS edition ON edition.id = detail.batch_id
JOIN read_model.projected_identity AS person ON person.entity_id = assignment.person_id
LEFT JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
LEFT JOIN ingestion.person_observation AS local_person
    ON (local_person.batch_id, local_person.source_entity_id) = (detail.batch_id, detail.person_key)
    AND edition.publication_scope <> ''
LEFT JOIN ingestion.organization_observation AS local_organization
    ON (local_organization.batch_id, local_organization.source_entity_id) = (detail.batch_id, detail.organization_key)
    AND edition.publication_scope <> '';

CREATE OR REPLACE VIEW knowledge.dated_appointment_claim_input AS
SELECT assignment.observation_id, assignment.person_id AS claimant_id, names.normalized_name,
       assignment.source, detail.effective_from AS starts_on
FROM read_model.projected_position AS assignment
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN ingestion.observation AS proof ON proof.id = assignment.observation_id
JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = assignment.person_id AND claimant.kind = 'person'
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
    AND organization.kind = 'organization'
WHERE detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
  AND detail.temporal_status = 'ended' AND NOT detail.temporal_conflict
  AND detail.effective_from_precision = 'day' AND detail.effective_to_precision = 'day'
  AND detail.effective_from < detail.effective_to AND detail.effective_to <= proof.observed_on
  AND proof.visibility = 'public' AND proof.assertion_kind = 'official_record'
  AND btrim(names.normalized_name) <> '';

CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, NULLIF(candidate.reference_id, '') AS reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.method = 'nominal_document' AND candidate.state = 'confirmed' AND candidate.rule_version = 2
AND read_model.position_source_proofs_are_public(assignment, detail.position_kind) AND EXISTS (
    SELECT FROM read_model.nominal_decision AS decision
    WHERE decision.observation_id = candidate.decision_observation_id AND decision.subject_id = candidate.subject_id
      AND (candidate.reference_id <> '' OR (
          decision.decision_kind = 'nomination'
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
          AND EXISTS (
              SELECT FROM knowledge.dated_appointment_claim AS claim
              WHERE claim.observation_id = assignment.observation_id AND claim.claimant_id = claimant.entity_id
                AND claim.source = assignment.source AND claim.source <> decision.source
                AND claim.normalized_name = names.normalized_name AND claim.normalized_name = decision.normalized_name
                AND (decision.effective_on = claim.starts_on OR (
                    decision.effective_on IS NULL AND decision.signed_on = claim.starts_on
                    AND EXISTS (
                        SELECT FROM read_model.dated_appointment_signature AS signature
                        WHERE signature.observation_id = decision.observation_id
                    )
                ))
          )
      ))
) AND EXISTS (
    SELECT FROM ingestion.public_observation AS proof WHERE proof.id = assignment.observation_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = claimant.entity_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = organization.entity_id
);

CREATE OR REPLACE VIEW read_model.shared_employment_candidate AS
SELECT declared.observation_id, declared.person_id, declared.employer_person_id AS employer_id,
       declared.employer_person_id, declared.employer_position_observation_id,
       NULL::text AS siren, NULL::text AS employer_source_name,
       'declared-parliamentary-employment'::text AS relation_type,
       declared.started_on, declared.started_precision, declared.ended_on, declared.ended_precision,
       ARRAY[declared.employer_observation_id, declared.employer_position_observation_id] AS corroboration_ids
FROM read_model.declared_parliamentary_employment AS declared
UNION ALL
SELECT collaboration.observation_id, collaboration.person_id, collaboration.employer_person_id,
       collaboration.employer_person_id, collaboration.employer_position_observation_id,
       NULL, NULL, 'official-parliamentary-employment',
       detail.effective_from, coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END),
       detail.effective_to, coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END),
       ARRAY[employer.observation_id, collaboration.employer_position_observation_id]
FROM ingestion.public_parliamentary_collaboration AS collaboration
JOIN ingestion.position_observation AS detail ON detail.observation_id = collaboration.observation_id
JOIN ingestion.observation AS proof ON proof.id = collaboration.observation_id AND proof.assertion_kind = 'official_record'
JOIN read_model.projected_identity AS employer ON employer.entity_id = collaboration.employer_person_id
WHERE NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
UNION ALL
SELECT position.observation_id, position.person_id, legal.entity_id,
       NULL, NULL, legal.siren, organization.normalized_name, 'documented-professional-employment',
       detail.effective_from, coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END),
       detail.effective_to, coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END),
       ARRAY[identifier.id, legal.observation_id]
FROM ingestion.position_observation AS detail
JOIN read_model.projected_position AS position ON position.observation_id = detail.observation_id
JOIN ingestion.batch AS edition ON edition.id = detail.batch_id
    AND (edition.source, edition.revision, edition.document_id) = (position.source, position.revision, position.document_id)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id)
    = (detail.batch_id, detail.organization_key)
LEFT JOIN ingestion.observation_document AS employment_document ON employment_document.observation_id = detail.observation_id
LEFT JOIN ingestion.observation_document AS identifier_document ON identifier_document.observation_id = organization.observation_id
CROSS JOIN LATERAL (
    SELECT id, locator, assertion_kind, source_record_id
    FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
) AS employment
CROSS JOIN LATERAL (
    SELECT id FROM ingestion.public_observation
    WHERE id = organization.observation_id AND source_record_id = employment.source_record_id
      AND assertion_kind = employment.assertion_kind
      AND (locator = employment.locator OR starts_with(locator, employment.locator || '/'))
    LIMIT 1
) AS identifier
CROSS JOIN LATERAL (
    SELECT legal.entity_id, legal.siren, legal.observation_id
    FROM read_model.legal_unit AS legal
    JOIN read_model.legal_unit_status AS status ON status.siren = legal.siren AND status.outcome = 'checked'
    WHERE legal.siren = substr(organization.registry_identifiers[1], 7)
    LIMIT 1
) AS legal
-- The ingestion type must explicitly certify employment. A generic professional
-- activity, a company office or a registry match does not establish that fact.
WHERE detail.position_kind = 'employment' AND NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
  AND read_model.position_source_proofs_are_public(position, detail.position_kind)
  AND read_model.career_edition_is_current(edition.source, edition.revision)
  AND (edition.publication_scope <> '' OR EXISTS (
      SELECT FROM read_model.projected_identity AS visible
      WHERE visible.entity_id = position.organization_id AND visible.observation_id = organization.observation_id
        AND (visible.source, visible.revision, visible.document_id) = (edition.source, edition.revision, edition.document_id)
  ))
  AND employment.assertion_kind IN ('official_record', 'declaration')
  AND cardinality(organization.registry_identifiers) = 1 AND organization.invalid_siret IS NOT TRUE
  AND organization.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
  AND coalesce(employment_document.document_id, edition.document_id) =
      coalesce(identifier_document.document_id, edition.document_id)
  AND coalesce(employment_document.document_id, edition.document_id) <> (
      SELECT coalesce(linked.document_id, batch.document_id)
      FROM ingestion.observation AS proof
      JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
      LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
      WHERE proof.id = legal.observation_id
  );
