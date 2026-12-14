-- Only installations with the historical citation reader use this proof.
DO $migration$
BEGIN
    IF to_regprocedure('read_model.mobility_opinion_subject_proof(bigint)') IS NULL THEN
        RETURN;
    END IF;

    CREATE OR REPLACE FUNCTION read_model.mobility_opinion_subject_proof(proof_id bigint)
    RETURNS TABLE (entity_id uuid, normalized_name text, scope text, opinion_on date, number text,
                   reference_id text, catalogue_batch_id uuid, cited_references text[])
    LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
        SELECT person.entity_id, person.normalized_name, catalogue.scope, catalogue.opinion_on,
               catalogue.number, catalogue.reference_id, catalogue.batch_id, named.document_references
        FROM read_model.identity_document_proof AS person
        JOIN ingestion.public_observation_by_id(proof_id) AS named
            ON named.id = person.observation_id AND named.assertion_kind = 'official_record'
        JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.revision, batch.document_id) =
            (named.batch_id, person.source, person.revision, person.document_id)
        JOIN ingestion.document AS pdf ON pdf.id = batch.document_id
        CROSS JOIN LATERAL (
            SELECT * FROM knowledge.mobility_opinion_catalogue_reference AS entry
            WHERE (entry.scope, entry.opinion_on, entry.reference_url) = (batch.publication_scope, named.observed_on, pdf.url)
            -- Keep the edition lookup correlated before checking public access. Preserve all matches.
            OFFSET 0
        ) AS catalogue
        WHERE person.observation_id = proof_id AND person.kind = 'person' AND person.source = 'hatvp-mobility-opinions'
          AND person.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
          AND person.normalized_name <> '';
    $$;
END;
$migration$;
