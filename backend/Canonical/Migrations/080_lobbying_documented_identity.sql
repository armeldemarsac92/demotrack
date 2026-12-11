CREATE TABLE knowledge.lobbying_documented_identity_link (
    canonical_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    alias_id uuid NOT NULL UNIQUE REFERENCES knowledge.identity (id),
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$'),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    publisher_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    registry_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    publisher_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    registry_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    former_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id)
);

CREATE FUNCTION knowledge.refresh_lobbying_documented_identity_links() RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    DELETE FROM knowledge.lobbying_documented_identity_link;

    INSERT INTO knowledge.lobbying_documented_identity_link (
        canonical_id, alias_id, siren, canonical_observation_id, alias_observation_id,
        publisher_organization_observation_id, registry_organization_observation_id, publisher_position_observation_id,
        registry_position_observation_id, former_position_observation_id
    )
    WITH publisher AS (
        SELECT person.entity_id, person.observation_id AS person_proof, person.normalized_name,
               lower(btrim(name.given_name)) AS given_name, lower(btrim(name.family_name)) AS family_name,
               organization.observation_id AS organization_proof, legal.normalized_name AS organization_name,
               substring(legal.registry_identifiers[1] FROM '^siren:([0-9]{9})$') AS siren,
               position.observation_id AS role_proof, role.normalized_title, former.observation_id AS former_proof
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
        JOIN ingestion.observation AS legal_proof ON legal_proof.id = legal.observation_id
        JOIN ingestion.observation_document AS filing ON filing.observation_id = legal.observation_id
        JOIN ingestion.document AS registration ON registration.id = filing.document_id
        JOIN read_model.projected_position AS former ON former.person_id = person.entity_id
            AND (former.source, former.revision) = (position.source, position.revision)
        JOIN ingestion.position_observation AS period ON period.observation_id = former.observation_id
        JOIN ingestion.observation AS former_proof ON former_proof.id = former.observation_id
        WHERE active.source = 'documented-transitions' AND role.position_kind = 'association_governance'
          AND role.normalized_title <> '' AND person.normalized_name <> ''
          AND period.position_kind = 'ministerial_office' AND period.temporal_status = 'ended'
          AND NOT role.temporal_conflict AND NOT period.temporal_conflict
          AND period.effective_to < role.effective_from
          AND role_proof.assertion_kind = 'official_record' AND person_proof.assertion_kind = 'official_record'
          AND former_proof.assertion_kind = 'official_record' AND legal_proof.assertion_kind = 'declaration'
          AND cardinality(legal.registry_identifiers) = 1 AND legal.invalid_siret IS NOT TRUE
          AND announcement.id <> biography.id AND registration.id NOT IN (announcement.id, biography.id)
          AND announcement.published_on IS NOT NULL AND registration.published_on IS NOT NULL
          AND announcement.url ~ '^https://[^/]+/' AND registration.url LIKE '%.pdf' AND biography.url LIKE '%.pdf'
          AND split_part(announcement.url, '/', 3) = split_part(registration.url, '/', 3)
          AND split_part(announcement.url, '/', 3) = split_part(biography.url, '/', 3)
          AND announcement.url = ANY (person_proof.document_references)
    ), matching AS (
        SELECT publisher.entity_id AS canonical_id, person.entity_id AS alias_id, publisher.siren,
               publisher.person_proof AS canonical_observation_id, person.observation_id AS alias_observation_id,
               publisher.organization_proof AS publisher_organization_observation_id,
               organization.observation_id AS registry_organization_observation_id,
               publisher.role_proof AS publisher_position_observation_id,
               position.observation_id AS registry_position_observation_id,
               publisher.former_proof AS former_position_observation_id,
               organization_proof.locator AS organization_locator, role_proof.locator AS role_locator,
               count(*) OVER (PARTITION BY publisher.entity_id) AS canonical_matches,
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
          AND legal.normalized_name = publisher.organization_name
          AND legal.organization_kind = 'registered_interest_organization'
          AND role.position_kind = 'registered_management' AND role.normalized_title = publisher.normalized_title
          AND organization_proof.assertion_kind = 'declaration' AND role_proof.assertion_kind = 'declaration'
          AND person_proof.assertion_kind = 'declaration' AND person_proof.source_record_id = role_proof.source_record_id
          AND person_proof.locator = role_proof.locator
    )
    SELECT canonical_id, alias_id, siren, canonical_observation_id, alias_observation_id,
           publisher_organization_observation_id, registry_organization_observation_id,
           publisher_position_observation_id, registry_position_observation_id, former_position_observation_id
    FROM matching
    WHERE canonical_matches = 1 AND alias_matches = 1
      AND organization_locator ~ '^\$\.publications\[[0-9]+\]$'
      AND role_locator ~ '\.dirigeants\[[0-9]+\]$'
      AND regexp_replace(role_locator, '\.dirigeants\[[0-9]+\]$', '') = organization_locator;
END;
$$;

-- Recheck every piece on read, including while a newly accepted edition awaits projection.
CREATE VIEW read_model.lobbying_documented_identity_proof AS
SELECT link.* FROM knowledge.lobbying_documented_identity_link AS link
WHERE EXISTS (SELECT FROM read_model.position AS former WHERE former.observation_id = link.former_position_observation_id)
  AND NOT EXISTS (
    SELECT FROM unnest(ARRAY[link.canonical_observation_id, link.alias_observation_id,
        link.publisher_organization_observation_id, link.registry_organization_observation_id,
        link.publisher_position_observation_id, link.registry_position_observation_id,
        link.former_position_observation_id]) AS piece(id)
    LEFT JOIN LATERAL (
        SELECT proof.id FROM ingestion.public_observation AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
        JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (batch.source, batch.revision)
        WHERE proof.id = piece.id
        LIMIT 1
    ) AS current ON true
    WHERE current.id IS NULL
);

CREATE VIEW read_model.lobbying_documented_identity_link_evidence AS
SELECT proof.canonical_id, proof.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       'siren:' || proof.siren AS reference_id, 1 AS rule_version, 'lobbying_documented_management'::text AS method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.lobbying_documented_identity_proof AS proof;

CREATE OR REPLACE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_candidate AS link WHERE link.state = 'confirmed' AND link.rule_version = 2
          AND (link.claimant_id = member_id OR link.subject_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.assemblee_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.hatvp_parliament_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.hatvp_parliament_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    -- If nominal evidence duplicates a government pair, it is already a neighbor.
    IF EXISTS (
        SELECT FROM knowledge.government_identity_proof AS proof
        WHERE proof.canonical_id = member_id OR proof.hatvp_id = member_id OR proof.jorf_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.government_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.senate_biography_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.senate_biography_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.lobbying_documented_identity_link AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.lobbying_documented_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link_evidence AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS nominal
UNION ALL
SELECT assembly.* FROM read_model.assemblee_identity_link_evidence AS assembly
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
        NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
        proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
  FROM read_model.hatvp_parliament_identity_link_evidence AS proof
  ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id)
UNION ALL
SELECT government.* FROM read_model.government_identity_link_evidence AS government
WHERE NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS nominal
    WHERE (nominal.canonical_id, nominal.alias_id) = (government.canonical_id, government.alias_id)
)
UNION ALL
SELECT senate.* FROM read_model.senate_biography_identity_link_evidence AS senate
UNION ALL
SELECT lobbying.* FROM read_model.lobbying_documented_identity_link_evidence AS lobbying;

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
SELECT proof.canonical_id, proof.alias_id, 'lobbying_documented_management'::text AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'lobbying_registry_management'::text, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, 'publisher_management', proof.publisher_position_observation_id),
    (4, 'publisher_siren', proof.publisher_organization_observation_id),
    (5, 'publisher_biography', proof.canonical_observation_id),
    (6, 'former_ministerial_office', proof.former_position_observation_id)
) AS piece(ordinal, kind, observation_id);

SELECT knowledge.refresh_lobbying_documented_identity_links();
