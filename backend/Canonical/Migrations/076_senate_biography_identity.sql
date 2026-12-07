CREATE TABLE knowledge.senate_biography_identity_link (
    canonical_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    alias_id uuid NOT NULL UNIQUE REFERENCES knowledge.identity (id),
    senate_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    biography_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    senate_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    biography_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    biography_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    first_mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    last_mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    mandate_observation_ids bigint[] NOT NULL
);

-- A newer export may omit a withdrawn row. Its accepted source proof still identifies the affected actor.
CREATE VIEW ingestion.senate_mandate_actor_evidence AS
SELECT proof.id AS observation_id, left(proof.external_id, -7) AS short_id, mandate.person_key AS actor_key
FROM ingestion.batch AS batch
JOIN ingestion.document AS edition ON edition.id = batch.document_id
JOIN ingestion.position_observation AS mandate ON mandate.batch_id = batch.id
JOIN ingestion.observation AS proof ON proof.id = mandate.observation_id
WHERE batch.source = 'senat' AND batch.publication_scope = ''
  AND edition.url = 'https://data.senat.fr/data/senateurs/export_sens.zip'
  AND mandate.organization_key = 'senat:org:senat' AND mandate.position_kind = 'parliamentary_mandate'
  AND mandate.person_key ~ '^senat:person:[A-Za-z0-9]{6}$'
  AND proof.assertion_kind = 'official_record' AND (proof.visibility = 'public' OR mandate.temporal_conflict)
  AND proof.external_id ~ '^senat:position:elusen:[0-9]+:senat:[A-Za-z0-9]{6}$'
  AND right(proof.external_id, 6) = right(mandate.person_key, 6)
  AND substring(proof.locator FROM '^export_sens\.sql#L[0-9]+ \(elusen:([0-9]+)\)$') = split_part(proof.external_id, ':', 4);

INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
SELECT observation_id, 'observation', short_id FROM ingestion.senate_mandate_actor_evidence
ON CONFLICT DO NOTHING;

CREATE VIEW knowledge.senate_mandate_withdrawal_dependency AS
SELECT withdrawal.external_id AS withdrawal_key, evidence.actor_key, evidence.observation_id,
       CASE WHEN evidence.observation_id IS NULL THEN 'unresolved'
            WHEN evidence.actor_count > 1 THEN 'ambiguous'
            ELSE 'verified' END AS status
FROM ingestion.withdrawal AS withdrawal
LEFT JOIN LATERAL (
    SELECT actor_key, max(observation_id) AS observation_id, count(*) OVER () AS actor_count
    FROM ingestion.senate_mandate_actor_evidence
    WHERE short_id = withdrawal.external_id
    GROUP BY actor_key
) AS evidence ON true
WHERE withdrawal.source = 'senat' AND withdrawal.scope = 'observation'
  AND withdrawal.external_id ~ '^senat:position:elusen:[0-9]+:senat$'
UNION ALL
SELECT external_id, 'senat:person:' || right(external_id, 6), NULL::bigint, 'explicit_actor'
FROM ingestion.withdrawal
WHERE source = 'senat' AND scope = 'observation'
  AND external_id ~ '^senat:position:elusen:[0-9]+:senat:[A-Za-z0-9]{6}$';

CREATE FUNCTION knowledge.refresh_senate_biography_identity_links() RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    DELETE FROM knowledge.senate_biography_identity_link;

    WITH current_batches AS (
        SELECT batch.id, batch.source, batch.revision
        FROM knowledge.source_projection AS projected
        JOIN ingestion.batch AS batch USING (source, revision)
        JOIN ingestion.document AS edition ON edition.id = batch.document_id
        -- Earlier mappings discarded rejected elusen rows and cannot attest complete coverage for an actor.
        WHERE batch.publication_scope = '' AND (
            batch.source = 'biographies' OR (batch.source = 'senat' AND edition.version = 'export_sens.sql:mandates-v2')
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
        JOIN ingestion.observation AS actor_proof ON actor_proof.id = actor.observation_id
        JOIN ingestion.organization_observation AS chamber
            ON (chamber.batch_id, chamber.source_entity_id) = (batch.id, 'senat:org:senat')
        JOIN ingestion.observation AS chamber_proof ON chamber_proof.id = chamber.observation_id
        WHERE batch.source = 'senat' AND actor.kind = 'person'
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
               count(*) OVER (PARTITION BY actor.canonical_id) AS actor_proofs,
               count(*) OVER (PARTITION BY role.alias_id) AS biography_proofs
        FROM senate_actors AS actor
        CROSS JOIN LATERAL (
            -- Every term must be coherent. The two dates define the outer bounds even when service has gaps.
            SELECT min(term.effective_from) AS first_start, max(term.effective_to) AS last_end,
                   (array_agg(term.observation_id ORDER BY term.effective_from, proof.external_id))[1] AS first_mandate_observation_id,
                   (array_agg(term.observation_id ORDER BY term.effective_to DESC, term.effective_from, proof.external_id))[1] AS last_mandate_observation_id,
                   array_agg(term.observation_id) AS mandate_observation_ids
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
    INSERT INTO knowledge.senate_biography_identity_link (
        canonical_id, alias_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
        senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
        first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids
    )
    SELECT canonical_id, alias_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
           senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
           first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids
    FROM compatible_proofs AS proof
    WHERE actor_proofs = 1 AND biography_proofs = 1
      AND NOT EXISTS (
          -- If no accepted row identifies the actor targeted by a short key, any actor may be affected.
          SELECT FROM knowledge.senate_mandate_withdrawal_dependency AS dependency
          WHERE dependency.actor_key = proof.actor_key OR dependency.status = 'unresolved'
      );
END;
$$;

CREATE VIEW read_model.senate_biography_identity_proof AS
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
WHERE NOT EXISTS (
    SELECT FROM unnest(link.mandate_observation_ids || ARRAY[link.canonical_observation_id, link.alias_observation_id,
        link.senate_organization_observation_id, link.biography_organization_observation_id,
        link.biography_position_observation_id]) AS proof(id)
    LEFT JOIN LATERAL (SELECT id FROM ingestion.public_observation WHERE id = proof.id LIMIT 1) AS visible ON true
    WHERE visible.id IS NULL
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source IN ('senat', 'senat-votes') AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (actor.source_entity_id, split_part(actor.source_entity_id, ':', 3),
                                     'canonical:person:' || actor.source_entity_id)
) AND NOT EXISTS (
    SELECT FROM knowledge.senate_mandate_withdrawal_dependency AS dependency
    WHERE dependency.actor_key = actor.source_entity_id OR dependency.status = 'unresolved'
);

CREATE VIEW read_model.senate_biography_identity_link_evidence AS
SELECT proof.canonical_id, proof.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       NULL::text AS reference_id, 1 AS rule_version, 'senate_biography_mandates'::text AS method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.senate_biography_identity_proof AS proof;

SELECT knowledge.refresh_senate_biography_identity_links();
