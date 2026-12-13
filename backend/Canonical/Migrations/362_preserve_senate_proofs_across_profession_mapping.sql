CREATE OR REPLACE FUNCTION read_model.senate_biography_candidates(affected_names text[])
RETURNS TABLE (
    canonical_id uuid, alias_id uuid, senate_batch_id uuid, biography_batch_id uuid,
    canonical_observation_id bigint, alias_observation_id bigint, senate_organization_observation_id bigint,
    biography_organization_observation_id bigint, biography_position_observation_id bigint,
    first_mandate_observation_id bigint, last_mandate_observation_id bigint, mandate_observation_ids bigint[], actor_key text
) LANGUAGE sql STABLE AS $$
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
            AND edition.version IN ('export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3')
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
    WHERE batch.source = 'biographies'
      AND (affected_names IS NULL OR lower(btrim(biography.display_name)) = ANY(affected_names))
      AND organization.display_name = 'Sénat' AND organization.sector = 'public'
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
          AND term.position_kind <> 'declared_profession'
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
$$;

CREATE OR REPLACE VIEW ingestion.current_senat_agas_candidate AS
SELECT candidate.*, document.published_on AS edition
FROM ingestion.senat_agas_candidate AS candidate
JOIN ingestion.senat_agas_edition AS edition ON edition.batch_id = candidate.batch_id
JOIN ingestion.batch AS batch ON batch.id = candidate.batch_id AND batch.source = 'senat-agas'
JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.batch AS archived ON archived.id = edition.senate_batch_id AND archived.source = 'senat'
JOIN ingestion.document AS archived_export ON archived_export.id = archived.document_id
JOIN ingestion.source AS senate_active ON senate_active.key = archived.source
JOIN ingestion.batch AS senate ON (senate.source, senate.revision) = (senate_active.key, senate_active.revision)
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (senate.source, senate.revision)
JOIN ingestion.document AS senate_export ON senate_export.id = senate.document_id
WHERE candidate.display_name IS NOT NULL
  -- The original reference stays archived. Reuse it across mappings of the same official bytes.
  AND (senate.id = archived.id OR (
      archived_export.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
      AND senate_export.url = archived_export.url
      AND senate_export.sha256 = edition.senate_export_sha256
      AND archived_export.sha256 = edition.senate_export_sha256
      AND archived_export.version IN ('export_sens.sql', 'export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3')
      AND senate_export.version IN ('export_sens.sql', 'export_sens.sql:mandates-v2', 'export_sens.sql:mandates-v3')
  ))
  AND NOT EXISTS (
      SELECT FROM unnest(ARRAY[candidate.actor_observation_id, candidate.mandate_observation_id,
          candidate.chamber_observation_id]) AS reference(id)
      LEFT JOIN ingestion.observation AS stored ON (stored.id, stored.batch_id) = (reference.id, archived.id)
      WHERE NOT EXISTS (
          SELECT FROM ingestion.public_observation AS current
          WHERE (current.batch_id, current.external_id, current.kind, current.locator, current.assertion_kind)
              = (senate.id, stored.external_id, stored.kind, stored.locator, stored.assertion_kind)
      )
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
        AND ((withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id)
          OR (withdrawal.scope = 'observation' AND withdrawal.external_id IN (candidate.occurrence_id, candidate.withdrawal_key)))
  );
