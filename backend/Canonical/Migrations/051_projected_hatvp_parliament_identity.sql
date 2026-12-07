ALTER VIEW read_model.hatvp_parliament_identity_proof RENAME TO hatvp_parliament_identity_candidate;

CREATE TABLE knowledge.hatvp_parliament_identity_link (
    reference_id text PRIMARY KEY REFERENCES ingestion.hatvp_parliament_reference (id),
    canonical_id uuid NOT NULL REFERENCES knowledge.identity (id),
    alias_id uuid NOT NULL REFERENCES knowledge.identity (id),
    canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    declaration_observation_id bigint NOT NULL REFERENCES ingestion.declaration_observation (observation_id),
    xml_document_id bigint NOT NULL REFERENCES ingestion.document (id),
    CHECK (canonical_id <> alias_id)
);

CREATE INDEX hatvp_parliament_identity_alias_idx ON knowledge.hatvp_parliament_identity_link (alias_id);
CREATE INDEX hatvp_parliament_identity_anchor_idx ON knowledge.hatvp_parliament_identity_link (canonical_id);

CREATE FUNCTION knowledge.refresh_hatvp_parliament_identity_links() RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.hatvp_parliament_identity_link', 0));

    WITH eligible AS MATERIALIZED (
        SELECT reference_id, canonical_id, alias_id, canonical_observation_id, alias_observation_id,
               declaration_observation_id, xml_document_id
        FROM read_model.hatvp_parliament_identity_candidate
    ), updated AS (
        INSERT INTO knowledge.hatvp_parliament_identity_link AS published
        SELECT * FROM eligible
        ON CONFLICT (reference_id) DO UPDATE SET
            canonical_id = EXCLUDED.canonical_id, alias_id = EXCLUDED.alias_id,
            canonical_observation_id = EXCLUDED.canonical_observation_id, alias_observation_id = EXCLUDED.alias_observation_id,
            declaration_observation_id = EXCLUDED.declaration_observation_id, xml_document_id = EXCLUDED.xml_document_id
        WHERE (published.canonical_id, published.alias_id, published.canonical_observation_id, published.alias_observation_id,
               published.declaration_observation_id, published.xml_document_id) IS DISTINCT FROM
              (EXCLUDED.canonical_id, EXCLUDED.alias_id, EXCLUDED.canonical_observation_id, EXCLUDED.alias_observation_id,
               EXCLUDED.declaration_observation_id, EXCLUDED.xml_document_id)
    )
    DELETE FROM knowledge.hatvp_parliament_identity_link AS published
    WHERE NOT EXISTS (SELECT FROM eligible WHERE eligible.reference_id = published.reference_id);
END;
$$;

CREATE VIEW read_model.hatvp_parliament_identity_proof AS
SELECT proof.*
FROM knowledge.hatvp_parliament_identity_link AS published
CROSS JOIN LATERAL (
    -- Check the stored decision's exact evidence at read time. A different candidate cannot replace it here.
    SELECT * FROM read_model.hatvp_parliament_identity_candidate AS current
    WHERE (current.reference_id, current.canonical_id, current.alias_id, current.canonical_observation_id,
           current.alias_observation_id, current.declaration_observation_id, current.xml_document_id) =
          (published.reference_id, published.canonical_id, published.alias_id, published.canonical_observation_id,
           published.alias_observation_id, published.declaration_observation_id, published.xml_document_id)
    LIMIT 1
) AS proof;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link AS nominal
UNION ALL
SELECT link.canonical_id, link.alias_id, NULL::bigint, NULL::bigint, NULL::text, 1,
       'exact_provider_id', link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id
FROM knowledge.assemblee_identity_link AS link
JOIN LATERAL (
    SELECT source_record_id FROM ingestion.public_observation WHERE id = link.canonical_observation_id LIMIT 1
) AS current_proof ON true
JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = link.alias_observation_id LIMIT 1
) AS archive_proof ON true
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
       NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
       proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
FROM read_model.hatvp_parliament_identity_proof AS proof
ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id);

SELECT knowledge.refresh_hatvp_parliament_identity_links();
