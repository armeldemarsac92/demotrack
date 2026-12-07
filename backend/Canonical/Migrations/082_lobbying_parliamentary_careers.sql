ALTER TABLE knowledge.lobbying_documented_identity_link
    DROP CONSTRAINT lobbying_documented_identity_link_pkey,
    ADD PRIMARY KEY (canonical_id, alias_id),
    ALTER COLUMN registry_organization_observation_id DROP NOT NULL,
    ALTER COLUMN registry_position_observation_id DROP NOT NULL,
    ADD COLUMN publisher_person_observation_id bigint REFERENCES ingestion.person_observation (observation_id),
    ADD COLUMN archived_mandate_observation_id bigint REFERENCES ingestion.position_observation (observation_id),
    ADD COLUMN registry_role_kind text;

CREATE OR REPLACE FUNCTION knowledge.refresh_lobbying_documented_identity_links() RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    DELETE FROM knowledge.lobbying_documented_identity_link;

    INSERT INTO knowledge.lobbying_documented_identity_link (
        canonical_id, alias_id, siren, canonical_observation_id, alias_observation_id,
        publisher_organization_observation_id, registry_organization_observation_id, publisher_position_observation_id,
        registry_position_observation_id, former_position_observation_id, publisher_person_observation_id,
        archived_mandate_observation_id, registry_role_kind
    )
    WITH publisher AS MATERIALIZED (
        SELECT person.entity_id, person.observation_id AS person_proof, person.normalized_name,
               lower(btrim(name.given_name)) AS given_name, lower(btrim(name.family_name)) AS family_name,
               organization.observation_id AS organization_proof,
               substring(legal.registry_identifiers[1] FROM '^siren:([0-9]{9})$') AS siren,
               position.observation_id AS role_proof, role.normalized_title, former.observation_id AS former_proof,
               coalesce(archive.current_id, archive.entity_id, person.entity_id) AS canonical_id,
               coalesce(archive.current_proof, archive.actor_proof, person.observation_id) AS canonical_proof,
               archive.mandate_proof AS archived_mandate
        FROM knowledge.source_projection AS active
        JOIN read_model.projected_position AS position ON (position.source, position.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS role ON role.observation_id = position.observation_id
        JOIN ingestion.observation AS role_proof ON role_proof.id = position.observation_id
        JOIN ingestion.observation_document AS release ON release.observation_id = position.observation_id
        JOIN ingestion.document AS announcement ON announcement.id = release.document_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
            AND (person.source, person.revision) = (position.source, position.revision)
        JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
        JOIN ingestion.observation AS person_proof ON person_proof.id = person.observation_id
        JOIN ingestion.observation_document AS attachment ON attachment.observation_id = person.observation_id
        JOIN ingestion.document AS biography ON biography.id = attachment.document_id
        JOIN read_model.projected_identity AS organization ON organization.entity_id = position.organization_id
            AND (organization.source, organization.revision) = (position.source, position.revision)
        JOIN ingestion.organization_observation AS legal ON legal.observation_id = organization.observation_id
        JOIN ingestion.observation AS legal_proof ON legal_proof.id = organization.observation_id
        JOIN ingestion.observation_document AS filing ON filing.observation_id = legal.observation_id
        JOIN ingestion.document AS registration ON registration.id = filing.document_id
        JOIN read_model.projected_position AS former ON former.person_id = person.entity_id
            AND (former.source, former.revision) = (position.source, position.revision)
        JOIN ingestion.position_observation AS period ON period.observation_id = former.observation_id
        JOIN ingestion.observation AS former_proof ON former_proof.id = former.observation_id
        JOIN ingestion.observation_document AS former_piece ON former_piece.observation_id = former.observation_id
        JOIN ingestion.document AS former_document ON former_document.id = former_piece.document_id
        LEFT JOIN LATERAL (
            SELECT actor.entity_id, actor.observation_id AS actor_proof, term.observation_id AS mandate_proof,
                   current_actor.canonical_id AS current_id, current_actor.canonical_observation_id AS current_proof,
                   count(*) OVER () AS matches
            FROM read_model.hatvp_parliament_actor_proof AS actor
            JOIN read_model.projected_position AS term ON term.person_id = actor.entity_id
            JOIN ingestion.position_observation AS dates ON dates.observation_id = term.observation_id
            JOIN ingestion.observation AS term_proof ON term_proof.id = dates.observation_id
            JOIN ingestion.person_observation AS actor_name ON actor_name.observation_id = actor.observation_id
            JOIN ingestion.organization_observation AS chamber
              ON (chamber.batch_id, chamber.source_entity_id) = (dates.batch_id, dates.organization_key)
            LEFT JOIN read_model.assemblee_identity_link_evidence AS current_actor ON current_actor.alias_id = actor.entity_id
            WHERE period.position_kind = 'parliamentary_mandate' AND actor.source = 'assemblee-archives'
              AND former_proof.source_record_id ~ '^PM[0-9]+$'
              AND actor.actor_key = 'assemblee:person:' || substring(former_document.url
                    FROM '^https://www\.assemblee-nationale\.fr/dyn/deputes/(PA[0-9]{1,6})/fonctions[?]archive=oui$')
              AND term_proof.source_record_id = former_proof.source_record_id
              AND lower(btrim(actor_name.given_name)) = lower(btrim(name.given_name))
              AND lower(btrim(actor_name.family_name)) = lower(btrim(name.family_name))
              AND (term.source, term.document_id) = (actor.source, actor.document_id)
              AND dates.position_kind = 'parliamentary_mandate' AND chamber.organization_kind = 'parliamentary_chamber'
              AND dates.temporal_status = 'ended' AND NOT dates.temporal_conflict
              AND (dates.effective_from, dates.effective_to) = (period.effective_from, period.effective_to)
              AND term_proof.assertion_kind = 'official_record'
        ) AS archive ON archive.matches = 1
        WHERE active.source = 'documented-transitions'
          AND role.position_kind IN ('association_governance', 'association_management')
          AND (period.position_kind = 'ministerial_office' OR archive.entity_id IS NOT NULL)
          AND role.normalized_title <> '' AND person.normalized_name <> ''
          AND period.temporal_status = 'ended' AND NOT role.temporal_conflict AND NOT period.temporal_conflict
          AND period.effective_to < role.effective_from
          AND role_proof.assertion_kind = 'official_record' AND person_proof.assertion_kind = 'official_record'
          AND former_proof.assertion_kind = 'official_record' AND legal_proof.assertion_kind = 'declaration'
          AND cardinality(legal.registry_identifiers) = 1 AND legal.invalid_siret IS NOT TRUE
          AND legal.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
          AND announcement.id <> biography.id AND registration.id NOT IN (announcement.id, biography.id)
          AND announcement.published_on IS NOT NULL AND registration.url LIKE '%.pdf' AND biography.url LIKE '%.pdf'
          AND announcement.url ~ '^https://[^/]+/'
          AND split_part(announcement.url, '/', 3) = split_part(registration.url, '/', 3)
          AND split_part(announcement.url, '/', 3) = split_part(biography.url, '/', 3)
          AND announcement.url = ANY (person_proof.document_references)
    ), matching AS (
        SELECT publisher.canonical_id, person.entity_id AS alias_id, publisher.siren,
               publisher.canonical_proof, person.observation_id AS alias_proof,
               publisher.organization_proof, organization.observation_id AS registry_organization,
               publisher.role_proof, position.observation_id AS registry_position,
               publisher.former_proof, publisher.person_proof, publisher.archived_mandate, role.position_kind,
               count(*) OVER (PARTITION BY publisher.canonical_id, publisher.siren, role.position_kind) AS canonical_matches,
               count(*) OVER (PARTITION BY person.entity_id) AS alias_matches
        FROM publisher
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying'
            AND organization.source_entity_id = 'lobbying:org:SIREN:' || publisher.siren
        JOIN ingestion.organization_observation AS legal ON legal.observation_id = organization.observation_id
        JOIN ingestion.observation AS organization_proof ON organization_proof.id = legal.observation_id
        JOIN ingestion.document AS export ON export.id = organization.document_id
        JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (organization.source, organization.revision)
        JOIN read_model.projected_position AS position ON position.organization_id = organization.entity_id
            AND (position.source, position.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS role ON role.observation_id = position.observation_id
        JOIN ingestion.observation AS role_proof ON role_proof.id = role.observation_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
            AND (person.source, person.revision) = (active.source, active.revision)
            AND person.normalized_name = publisher.normalized_name
        JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
            AND lower(btrim(name.given_name)) = publisher.given_name
            AND lower(btrim(name.family_name)) = publisher.family_name
        JOIN ingestion.observation AS person_proof ON person_proof.id = person.observation_id
        WHERE export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND legal.registry_identifiers = ARRAY['siren:' || publisher.siren]
          AND legal.organization_kind = 'registered_interest_organization'
          AND role.normalized_title = publisher.normalized_title
          AND organization_proof.assertion_kind = 'declaration' AND role_proof.assertion_kind = 'declaration'
          AND person_proof.assertion_kind = 'declaration' AND person_proof.source_record_id = role_proof.source_record_id
          AND person_proof.locator = role_proof.locator
          AND organization_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND ((role.position_kind = 'registered_management' AND role_proof.locator ~ '\.dirigeants\[[0-9]+\]$')
            OR (role.position_kind = 'lobbying_representative' AND role_proof.locator ~ '\.collaborateurs\[[0-9]+\]$'))
          AND regexp_replace(role_proof.locator, '\.(dirigeants|collaborateurs)\[[0-9]+\]$', '') = organization_proof.locator
    ), parliamentary AS (
        SELECT publisher.*, count(*) OVER (PARTITION BY entity_id) AS matches
        FROM publisher WHERE archived_mandate IS NOT NULL
    )
    SELECT canonical_id, alias_id, siren, canonical_proof, alias_proof, organization_proof, registry_organization,
           role_proof, registry_position, former_proof, person_proof, archived_mandate, position_kind
    FROM matching WHERE canonical_matches = 1 AND alias_matches = 1
    UNION ALL
    SELECT canonical_id, entity_id, siren, canonical_proof, person_proof, organization_proof, NULL,
           role_proof, NULL, former_proof, person_proof, archived_mandate, NULL
    FROM parliamentary WHERE matches = 1;
END;
$$;

-- Check source visibility only for stored candidates. Keep the publication views
-- out of the outer query plan used for all types of identity link.
CREATE FUNCTION read_model.documentary_role_person(observation bigint)
RETURNS uuid LANGUAGE sql STABLE STRICT AS $$
    SELECT role.person_id
    FROM read_model.projected_position AS role
    JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
    JOIN LATERAL (
        SELECT FROM read_model.identity WHERE entity_id = role.person_id LIMIT 1
    ) AS person ON true
    JOIN LATERAL (
        SELECT FROM read_model.identity WHERE entity_id = role.organization_id LIMIT 1
    ) AS organization ON true
    WHERE role.observation_id = observation AND read_model.position_source_proofs_are_public(role, detail.position_kind);
$$;

CREATE FUNCTION read_model.lobbying_documented_proof_visible(link knowledge.lobbying_documented_identity_link)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    archive_person uuid;
BEGIN
    IF read_model.documentary_role_person(link.former_position_observation_id) IS NULL THEN
        RETURN false;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.identity_evidence AS publisher
        CROSS JOIN LATERAL knowledge.identity_exclusion_partners(publisher.entity_id) AS excluded
        WHERE publisher.observation_id = link.publisher_person_observation_id AND excluded = link.alias_id
    ) THEN
        RETURN false;
    END IF;
    IF link.archived_mandate_observation_id IS NOT NULL THEN
        archive_person := read_model.documentary_role_person(link.archived_mandate_observation_id);
        IF NOT EXISTS (
                SELECT FROM read_model.hatvp_parliament_actor_proof AS actor
                WHERE actor.entity_id = archive_person AND actor.source = 'assemblee-archives'
            )
            OR EXISTS (SELECT FROM knowledge.identity_exclusion_partners(link.canonical_id) AS excluded WHERE excluded = archive_person)
            OR EXISTS (
                SELECT FROM knowledge.identity_evidence AS publisher
                CROSS JOIN LATERAL knowledge.identity_exclusion_partners(publisher.entity_id) AS excluded
                WHERE publisher.observation_id = link.publisher_person_observation_id
                  AND excluded IN (link.canonical_id, archive_person)
            )
        THEN
            RETURN false;
        END IF;
    END IF;

    RETURN NOT EXISTS (
        SELECT FROM unnest(ARRAY[link.canonical_observation_id, link.alias_observation_id,
            link.publisher_person_observation_id, link.publisher_organization_observation_id, link.registry_organization_observation_id,
            link.publisher_position_observation_id, link.registry_position_observation_id, link.former_position_observation_id,
            link.archived_mandate_observation_id]) AS piece(id)
        LEFT JOIN LATERAL (
            SELECT proof.id FROM ingestion.public_observation AS proof
            JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
            JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
            JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (batch.source, batch.revision)
            WHERE proof.id = piece.id
            LIMIT 1
        ) AS current ON true
        WHERE piece.id IS NOT NULL AND current.id IS NULL
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT link.* FROM knowledge.lobbying_documented_identity_link AS link
WHERE read_model.lobbying_documented_proof_visible(link);

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_link_evidence AS
SELECT proof.canonical_id, proof.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       'siren:' || proof.siren AS reference_id, 2 AS rule_version,
       CASE WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.lobbying_documented_identity_proof AS proof;

CREATE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, CASE WHEN proof.registry_role_kind = 'lobbying_representative' THEN 'lobbying_registry_representation'
             ELSE 'lobbying_registry_management' END, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, 'publisher_management', proof.publisher_position_observation_id),
    (4, 'publisher_siren', proof.publisher_organization_observation_id),
    (5, 'publisher_biography', proof.publisher_person_observation_id),
    (6, CASE WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;

CREATE OR REPLACE VIEW read_model.identity_link_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id, 'government_appointment'::text AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.government_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'directory_affiliation'::text, proof.dila_observation_id),
    (2, 'appointment', proof.jorf_observation_id),
    (3, 'declaration', proof.hatvp_declaration_observation_id),
    (4, 'declared_mandate', proof.hatvp_observation_id)
) AS piece(ordinal, kind, observation_id)
UNION ALL
SELECT proof.canonical_id, proof.alias_id, 'senate_biography_mandates'::text,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.senate_biography_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'senate_member'::text, proof.canonical_observation_id),
    (2, 'official_biography', proof.biography_position_observation_id),
    (3, 'first_senate_mandate', proof.first_mandate_observation_id),
    (4, 'last_senate_mandate', nullif(proof.last_mandate_observation_id, proof.first_mandate_observation_id))
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL
UNION ALL
SELECT * FROM read_model.lobbying_documented_identity_documentary_observation;

CREATE FUNCTION read_model.is_redundant_documented_position(canonical_id uuid, alias_id uuid, observation_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS corroborated
        WHERE (corroborated.canonical_id, corroborated.alias_id) = ($1, $2)
          AND NOT read_model.identity_link_excluded($1, $2)
          AND ((corroborated.registry_role_kind = 'registered_management' AND corroborated.registry_position_observation_id = $3)
            OR (corroborated.registry_role_kind IS NULL AND corroborated.former_position_observation_id = $3))
    );
$$;

SELECT knowledge.refresh_lobbying_documented_identity_links();

ALTER TABLE knowledge.lobbying_documented_identity_link
    ALTER COLUMN publisher_person_observation_id SET NOT NULL,
    ADD CHECK (CASE WHEN registry_role_kind IS NULL
                   THEN archived_mandate_observation_id IS NOT NULL
                     AND registry_organization_observation_id IS NULL AND registry_position_observation_id IS NULL
                   ELSE registry_role_kind IN ('registered_management', 'lobbying_representative')
                     AND registry_organization_observation_id IS NOT NULL AND registry_position_observation_id IS NOT NULL
               END);
