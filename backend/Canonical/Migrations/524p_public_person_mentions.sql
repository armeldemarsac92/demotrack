-- Match the five pieces of the same official collaboration on both schemas.
-- A former position, a declaration and a parliamentary employer's mandate
-- represent different claims even when the titles coincide.
CREATE OR REPLACE VIEW ingestion.public_parliamentary_collaboration AS
SELECT role.observation_id, role.person_id, role.employer_person_id, role.employer_position_observation_id,
       role.source, role.revision, role.document_id
FROM read_model.projected_position AS role
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.position_observation
    WHERE observation_id = role.observation_id AND position_kind = 'parliamentary_collaboration'
      AND temporal_status <> 'planned' AND NOT temporal_conflict
    LIMIT 1
) detail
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
JOIN LATERAL (
    SELECT * FROM ingestion.position_observation
    WHERE observation_id = role.employer_position_observation_id AND position_kind = 'parliamentary_mandate'
      AND temporal_status <> 'planned' AND NOT temporal_conflict
    LIMIT 1
) AS office ON office.observation_id = mandate.observation_id
    AND (office.batch_id, office.person_key, office.organization_key) =
        (detail.batch_id, detail.employer_person_key, detail.organization_key)
JOIN read_model.projected_identity AS collaborator ON collaborator.entity_id = role.person_id
    AND collaborator.kind = 'person' AND collaborator.source_entity_id = detail.person_key
    AND (collaborator.source, collaborator.revision, collaborator.document_id) = (role.source, role.revision, role.document_id)
JOIN read_model.projected_identity AS employer ON employer.entity_id = role.employer_person_id
    AND employer.kind = 'person' AND employer.source_entity_id = detail.employer_person_key
    AND (employer.source, employer.revision, employer.document_id) = (role.source, role.revision, role.document_id)
JOIN read_model.projected_identity AS chamber ON chamber.entity_id = role.organization_id
    AND chamber.kind = 'organization' AND chamber.source_entity_id = detail.organization_key
    AND (chamber.source, chamber.revision, chamber.document_id) = (role.source, role.revision, role.document_id)
JOIN ingestion.organization_observation body ON body.observation_id = chamber.observation_id
    AND body.organization_kind = 'parliamentary_chamber'
WHERE role.employer_person_id IS NOT NULL AND role.employer_position_observation_id IS NOT NULL
  AND NOT EXISTS (SELECT FROM ingestion.person_mention m WHERE m.observation_id = employer.observation_id)
  AND role.person_id <> role.employer_person_id
  AND NOT EXISTS (
      SELECT FROM ingestion.person_mention m
      WHERE m.observation_id = collaborator.observation_id AND m.position_key IS DISTINCT FROM role.external_id
  )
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
            AND NOT EXISTS (
                SELECT FROM ingestion.observation_document linked
                JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                WHERE linked.observation_id = proof.id
            )
          LIMIT 1
      ) AS visible);

-- Keep this lookup scoped to one position and reuse its plan. Inlining
-- the five witnesses in every ordinary career query can exhaust its deadline.
CREATE FUNCTION read_model.collaboration_position_is_public(position_proof bigint, participant uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.public_parliamentary_collaboration live
        WHERE (live.observation_id, live.person_id) = (position_proof, participant) OFFSET 0
    )
$$;

-- Only a person with a position-dependent key needs this additional
-- witness. Unsupported or ambiguous mentions are not autonomous identities.
CREATE FUNCTION read_model.person_mention_is_public(person_proof bigint) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    required_position text;
BEGIN
    SELECT position_key INTO required_position FROM ingestion.person_mention WHERE observation_id = person_proof;
    IF NOT FOUND THEN RETURN true; END IF;
    RETURN EXISTS (
        SELECT FROM ingestion.person_observation person
        JOIN ingestion.observation evidence ON (evidence.batch_id, evidence.external_id) = (person.batch_id, required_position)
        JOIN read_model.projected_identity actor ON actor.observation_id = person.observation_id
        WHERE person.observation_id = person_proof
          AND read_model.collaboration_position_is_public(evidence.id, actor.entity_id)
    );
END;
$$;

-- An identifier and a name from the same mention share its fate.
CREATE OR REPLACE VIEW knowledge.registered_person AS
SELECT actor.entity_id, registration.observation_id, registration.authority, registration.identifier,
       registration.is_primary, registration.reference_id, registration.record_locator, document.sha256 AS document_sha256
FROM ingestion.person_registration registration
JOIN ingestion.person_observation person USING (observation_id)
CROSS JOIN LATERAL (
    SELECT * FROM read_model.projected_identity
    WHERE observation_id = person.observation_id AND kind = 'person'
      AND source_entity_id = person.source_entity_id
    LIMIT 1
) AS actor
JOIN ingestion.batch batch ON batch.id = person.batch_id AND batch.publication_scope = ''
    AND (batch.source, batch.revision, batch.document_id) = (actor.source, actor.revision, actor.document_id)
LEFT JOIN ingestion.observation_document original ON original.observation_id = registration.observation_id
JOIN ingestion.document document ON document.id = coalesce(original.document_id, batch.document_id)
JOIN knowledge.source_projection current ON (current.source, current.revision) = (actor.source, actor.revision)
JOIN knowledge.identity registered ON registered.id = actor.entity_id
    AND (registered.source, registered.kind, registered.source_entity_id) =
        (actor.source, actor.kind, actor.source_entity_id)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation proof
    WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id, proof.source_record_id) =
          (actor.observation_id, batch.id, actor.kind, actor.external_id, actor.source_record_id)
      AND proof.assertion_kind = 'official_record'
    LIMIT 1
) AS visible
WHERE read_model.person_mention_is_public(registration.observation_id)
  AND NOT EXISTS (
    SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
      AND newer.publication_scope = '' AND newer.revision > batch.revision);

-- The restored schema exposes additional evidence columns. Keep its shape,
-- with the same requirement on persons as on a new installation.
DO $identity$
BEGIN
    IF to_regclass('read_model.identity_document_candidate') IS NULL THEN
        CREATE OR REPLACE VIEW read_model.identity AS
        SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id,
               entry.source, entry.source_entity_id, entry.revision, entry.document_id
        FROM read_model.projected_identity entry
        CROSS JOIN LATERAL (
            SELECT FROM ingestion.public_observation WHERE id = entry.observation_id LIMIT 1
        ) visible
        LEFT JOIN ingestion.organization_observation org ON org.observation_id = entry.observation_id
        WHERE NOT EXISTS (SELECT FROM knowledge.superseded_edition old
                          WHERE (old.source, old.revision) = (entry.source, entry.revision))
          AND (entry.kind <> 'person' OR read_model.person_mention_is_public(entry.observation_id))
          AND (org.organization_kind IS NULL OR org.organization_kind NOT IN ('declared_organization', 'declared_municipality')
               OR EXISTS (
                   SELECT FROM read_model.projected_position role
                   CROSS JOIN LATERAL (
                       SELECT FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
                   ) active
                   WHERE (role.organization_id, role.source, role.document_id, role.source_record_id) =
                         (entry.entity_id, entry.source, entry.document_id, entry.source_record_id)
               ));

        CREATE OR REPLACE FUNCTION read_model.directory_source_proof_is_public(entry read_model.projected_identity)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
            SELECT CASE WHEN entry.kind = 'person' THEN read_model.person_mention_is_public(entry.observation_id)
                        ELSE EXISTS (SELECT FROM read_model.identity WHERE entity_id = entry.entity_id) END
        $$;

        CREATE OR REPLACE FUNCTION read_model.directory_identity_state(identity_id uuid) RETURNS text
        LANGUAGE sql STABLE STRICT AS $$
            SELECT CASE WHEN EXISTS (
                SELECT FROM read_model.projected_identity p JOIN ingestion.person_mention m USING (observation_id)
                WHERE p.entity_id = identity_id
            ) THEN 'provisional'
            WHEN EXISTS (SELECT FROM read_model.current_person_link WHERE canonical_id = identity_id) THEN 'corroborated'
            ELSE 'source_identity' END
        $$;

        CREATE OR REPLACE VIEW read_model.supported_position AS
        SELECT entry.observation_id, entry.person_id, entry.organization_id, detail.title, detail.normalized_title,
               detail.position_kind, detail.temporal_status, proof.observed_on, detail.effective_from, detail.effective_to,
               entry.source, entry.revision, entry.document_id, entry.external_id,
               proof.locator, proof.assertion_kind, proof.document_references
        FROM read_model.projected_position entry
        JOIN ingestion.position_observation detail ON detail.observation_id = entry.observation_id
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = entry.observation_id LIMIT 1
        ) proof
        JOIN read_model.identity person ON person.entity_id = entry.person_id
        LEFT JOIN read_model.identity organization ON organization.entity_id = entry.organization_id
        WHERE (entry.organization_id IS NULL OR organization.entity_id IS NOT NULL)
          AND (entry.employer_person_id IS NULL OR
               read_model.collaboration_position_is_public(entry.observation_id, entry.person_id));
        RETURN;
    END IF;

    CREATE OR REPLACE FUNCTION read_model.position_source_proofs_are_public(entry read_model.projected_position, kind text)
     RETURNS boolean
     LANGUAGE plpgsql STABLE STRICT
    AS $$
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
        IF entry.employer_person_id IS NOT NULL THEN
            RETURN read_model.collaboration_position_is_public(entry.observation_id, entry.person_id);
        END IF;
        RETURN true;
    END;
    $$;

    CREATE OR REPLACE VIEW read_model.identity_document_candidate AS
    SELECT p.entity_id, p.kind, p.display_name, p.normalized_name, p.observation_id, p.source,
           p.source_entity_id, p.revision, p.document_id, p.source_record_id,
           CASE WHEN m.observation_id IS NOT NULL THEN 'provisional' ELSE 'source_identity' END AS identity_state,
           true AS needs_public_observation
    FROM read_model.projected_identity p
    LEFT JOIN ingestion.batch origin ON (origin.source, origin.revision) = (p.source, p.revision)
    LEFT JOIN ingestion.person_mention m ON m.observation_id = p.observation_id
    WHERE CASE WHEN origin.publication_scope <> '' THEN read_model.graph_scope_is_current(
                   origin.source, origin.publication_scope, origin.revision) ELSE true END
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = p.document_id)
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal w
          WHERE w.source = p.source AND w.scope = 'observation' AND w.external_id IN (p.external_id, p.source_record_id))
      AND NOT EXISTS (
          SELECT FROM read_model.projected_nominal_decision decision
          JOIN ingestion.withdrawal w ON w.source = decision.source AND w.scope = 'document'
              AND w.external_id IN (decision.text_id, decision.article_id)
          JOIN ingestion.batch edition ON (edition.source, edition.revision) = (decision.source, decision.revision)
          WHERE origin.id IS NOT NULL AND (decision.source, decision.source_record_id) = (p.source, p.source_record_id)
            AND (decision.revision = p.revision OR origin.publication_scope = '' AND edition.publication_scope = ''))
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key alias
          JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) = (p.source, alias.scope, alias.external_id)
          WHERE alias.observation_id = p.observation_id);

    CREATE OR REPLACE FUNCTION read_model.identity_source_proof_is_public(entry read_model.projected_identity)
    RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
    DECLARE
        category text;
        directory boolean;
    BEGIN
        IF entry.kind = 'person' THEN RETURN read_model.person_mention_is_public(entry.observation_id); END IF;

        SELECT org.organization_kind, b.publication_scope = '' INTO category, directory
        FROM ingestion.organization_observation org JOIN ingestion.batch b ON b.id = org.batch_id
        WHERE org.observation_id = entry.observation_id;
        IF category IN ('declared_organization', 'declared_municipality') THEN
            RETURN EXISTS (
                SELECT FROM read_model.projected_position role
                CROSS JOIN LATERAL (
                    SELECT FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
                ) proof
                WHERE (role.organization_id, role.source, role.document_id, role.source_record_id) =
                      (entry.entity_id, entry.source, entry.document_id, entry.source_record_id)
            );
        ELSIF category = 'legal_unit' THEN
            RETURN EXISTS (SELECT FROM read_model.legal_unit unit
                           WHERE (unit.observation_id, unit.entity_id) = (entry.observation_id, entry.entity_id));
        ELSIF directory AND category = 'documented_organization' THEN
            RETURN read_model.biography_organization_proof(entry.observation_id) IS NOT NULL;
        END IF;
        RETURN true;
    END;
    $$;
END;
$identity$;

CREATE OR REPLACE VIEW read_model.published_identity AS
SELECT i.* FROM read_model.identity i
WHERE CASE WHEN i.kind = 'organization' AND EXISTS (
               SELECT FROM ingestion.organization_observation unit
               WHERE unit.observation_id = i.observation_id AND unit.organization_kind = 'legal_unit'
           ) THEN read_model.search_registration(i.observation_id, i.source_entity_id)
           ELSE read_model.observation_is_published(i.observation_id) END;
