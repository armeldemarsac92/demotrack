-- The restored schema already publishes and revokes these edges.
DO $migration$
BEGIN
    IF to_regclass('ingestion.public_parliamentary_collaboration') IS NOT NULL THEN
        RETURN;
    END IF;

    CREATE OR REPLACE FUNCTION read_model.directory_identity_state(identity_id uuid) RETURNS text
    LANGUAGE sql STABLE STRICT AS $state$
        SELECT CASE WHEN EXISTS (
            SELECT FROM read_model.projected_position AS role
            WHERE role.person_id = identity_id AND role.employer_person_id IS NOT NULL
        ) THEN 'provisional' ELSE 'source_identity' END
    $state$;

    CREATE VIEW ingestion.public_parliamentary_collaboration AS
    SELECT role.observation_id, role.person_id, role.employer_person_id, role.employer_position_observation_id,
           role.source, role.revision, role.document_id
    FROM read_model.projected_position AS role
    JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
    JOIN ingestion.batch AS batch ON batch.id = detail.batch_id AND
        (batch.source, batch.revision, batch.document_id) = (role.source, role.revision, role.document_id)
    CROSS JOIN LATERAL (
        SELECT FROM knowledge.published_revision AS published
        WHERE (published.source, published.scope, published.revision) =
              (batch.source, batch.publication_scope, batch.revision) AND published.visible
        LIMIT 1
    ) AS edition
    JOIN read_model.projected_position AS mandate ON mandate.observation_id = role.employer_position_observation_id
        AND (mandate.person_id, mandate.organization_id, mandate.external_id) =
            (role.employer_person_id, role.organization_id, detail.employer_position_key)
        AND (mandate.source, mandate.revision, mandate.document_id) = (role.source, role.revision, role.document_id)
    JOIN ingestion.position_observation AS office ON office.observation_id = mandate.observation_id
        AND (office.batch_id, office.person_key, office.organization_key) =
            (detail.batch_id, detail.employer_person_key, detail.organization_key)
        AND office.position_kind = 'parliamentary_mandate'
    JOIN read_model.projected_identity AS collaborator ON collaborator.entity_id = role.person_id
        AND collaborator.kind = 'person' AND collaborator.source_entity_id = detail.person_key
        AND (collaborator.source, collaborator.revision, collaborator.document_id) = (role.source, role.revision, role.document_id)
    JOIN read_model.projected_identity AS employer ON employer.entity_id = role.employer_person_id
        AND employer.kind = 'person' AND employer.source_entity_id = detail.employer_person_key
        AND (employer.source, employer.revision, employer.document_id) = (role.source, role.revision, role.document_id)
    JOIN read_model.projected_identity AS chamber ON chamber.entity_id = role.organization_id
        AND chamber.kind = 'organization' AND chamber.source_entity_id = detail.organization_key
        AND (chamber.source, chamber.revision, chamber.document_id) = (role.source, role.revision, role.document_id)
    WHERE detail.position_kind = 'parliamentary_collaboration' AND detail.temporal_status <> 'planned'
      AND role.person_id <> role.employer_person_id
      AND CASE WHEN batch.publication_scope = '' THEN batch.revision = (
          SELECT latest.revision FROM ingestion.batch AS latest
          WHERE latest.source = batch.source AND latest.publication_scope = ''
          ORDER BY latest.revision DESC LIMIT 1
      ) ELSE EXISTS (
          SELECT FROM ingestion.source_scope AS accepted
          WHERE (accepted.source, accepted.scope, accepted.revision) =
                (batch.source, batch.publication_scope, batch.revision)) END
      AND 5 = (
          SELECT count(*)
          FROM (VALUES (role.observation_id), (mandate.observation_id), (collaborator.observation_id),
                       (employer.observation_id), (chamber.observation_id)) AS witness(observation_id)
          CROSS JOIN LATERAL (
              SELECT FROM ingestion.public_observation AS proof
              WHERE (proof.id, proof.batch_id) = (witness.observation_id, batch.id)
                AND (proof.id <> role.observation_id OR proof.assertion_kind = 'official_record')
              LIMIT 1
          ) AS visible);

    CREATE OR REPLACE VIEW read_model.graph_fact AS
    SELECT p.person_id AS from_id, coalesce(employment.employer_person_id, p.organization_id) AS to_id,
           CASE WHEN employment.employer_person_id IS NOT NULL THEN 'EMPLOYED_BY'
                WHEN p.position_kind IN ('administrative_assignment', 'parliamentary_mandate', 'public_mandate', 'elected_mandate')
                    THEN 'HOLDS_OFFICE_AT'
                WHEN p.position_kind IN ('management', 'registered_management') THEN 'MANAGES'
                WHEN p.position_kind = 'lobbying_representative' THEN 'REPRESENTS'
                ELSE 'HOLDS_POSITION_AT' END AS relationship_type,
           'position'::text AS fact_kind, p.observation_id, p.source, p.revision, p.title,
           p.effective_from, p.effective_to,
           coalesce(d.effective_from_precision, CASE WHEN p.effective_from IS NOT NULL THEN 'day' END) AS effective_from_precision,
           coalesce(d.effective_to_precision, CASE WHEN p.effective_to IS NOT NULL THEN 'day' END) AS effective_to_precision,
           p.observed_on, p.assertion_kind, p.locator, p.document_id, p.external_id, batch.publication_scope
    FROM read_model.supported_position AS p
    JOIN ingestion.position_observation AS d ON d.observation_id = p.observation_id
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (p.source, p.revision)
    LEFT JOIN LATERAL (
        SELECT role.employer_person_id FROM ingestion.public_parliamentary_collaboration AS role
        WHERE role.observation_id = p.observation_id AND d.position_kind = 'parliamentary_collaboration'
          AND d.employer_person_key IS NOT NULL AND d.employer_position_key IS NOT NULL
        LIMIT 1
    ) AS employment ON true
    WHERE p.organization_id IS NOT NULL AND p.temporal_status <> 'planned'
      -- An unproven employer claim cannot turn into a position at the chamber.
      AND (employment.employer_person_id IS NOT NULL OR p.position_kind <> 'parliamentary_collaboration'
           OR (d.employer_person_key IS NULL AND d.employer_position_key IS NULL))
    UNION ALL
    SELECT r.subject_id, r.object_id, detail.relationship_type, 'relationship',
           r.observation_id, r.source, r.revision, NULL, NULL, NULL, NULL, NULL,
           proof.observed_on, proof.assertion_kind, proof.locator, r.document_id,
           r.external_id, batch.publication_scope
    FROM read_model.projected_relationship r
    JOIN ingestion.relationship_observation detail USING (observation_id)
    JOIN ingestion.observation proof ON proof.id = r.observation_id AND proof.visibility = 'public'
    JOIN ingestion.batch batch ON batch.id = proof.batch_id;

    CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
    RETURNS boolean LANGUAGE sql STABLE STRICT COST 5000 AS $$
        SELECT CASE WHEN (edge).relationship_type = 'EMPLOYED_BY' THEN
            (edge).fact_kind = 'position' AND (edge).assertion_kind = 'official_record' AND EXISTS (
                SELECT FROM ingestion.public_parliamentary_collaboration AS role
                WHERE (role.observation_id, role.person_id, role.employer_person_id) =
                    ((edge).observation_id, (edge).from_id, (edge).to_id)
                  AND (role.source, role.revision, role.document_id) = ((edge).source, (edge).revision, (edge).document_id)
                LIMIT 1
            )
        ELSE EXISTS (
            SELECT FROM knowledge.published_revision AS published
            WHERE (published.source, published.revision) = ((edge).source, (edge).revision)
              AND published.visible
              AND CASE WHEN published.scope = '' THEN published.revision = (
                  SELECT latest.revision FROM ingestion.batch AS latest
                  WHERE latest.source = published.source AND latest.publication_scope = ''
                  ORDER BY latest.revision DESC LIMIT 1
              ) ELSE EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                      (published.source, published.scope, published.revision)) END
              AND CASE WHEN (edge).fact_kind = 'relationship' THEN EXISTS (
                  SELECT FROM read_model.relationship r
                  WHERE (r.observation_id, r.subject_id, r.object_id, r.document_id) =
                      ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
              ) ELSE EXISTS (
                  SELECT FROM read_model.supported_position p
                  JOIN ingestion.position_observation d USING (observation_id)
                  WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                      ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
                    AND p.temporal_status <> 'planned'
                    AND (p.position_kind <> 'parliamentary_collaboration'
                         OR (d.employer_person_key IS NULL AND d.employer_position_key IS NULL))
              ) END
        ) END;
    $$;
END
$migration$;
