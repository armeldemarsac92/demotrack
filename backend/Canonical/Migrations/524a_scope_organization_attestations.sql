-- Keep the existing direct identifier rules. In the attachment branch added
-- by 515, only verified organization keys can contribute a SIREN. Resolve
-- the public organization after grouping all its independent attestations.
DO $migration$
DECLARE
    branches text[] := regexp_split_to_array(pg_get_viewdef('knowledge.organization_siren'::regclass, true), '\nUNION ALL\n');
BEGIN
    IF cardinality(branches) <> 2 OR position('ingestion.verified_biography_organization' IN branches[2]) = 0 THEN
        RAISE EXCEPTION 'Unexpected organization SIREN branches';
    END IF;
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.organization_siren AS
        %s
        UNION ALL
        SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
               entry.document_id, o.batch_id, supported.siren, ARRAY['siren:' || supported.siren], 'identity'::text
        FROM (
            SELECT v.batch_id, v.organization_key, min(v.siren) AS siren
            FROM ingestion.verified_biography_organization v
            GROUP BY v.batch_id, v.organization_key
            HAVING count(DISTINCT v.siren) = 1
        ) supported
        JOIN ingestion.organization_observation o
          ON (o.batch_id, o.source_entity_id) = (supported.batch_id, supported.organization_key)
        JOIN read_model.projected_identity entry ON entry.observation_id = o.observation_id
        JOIN ingestion.public_observation proof ON proof.id = o.observation_id
        WHERE entry.kind = 'organization' AND o.organization_kind = 'documented_organization'
          AND entry.source_entity_id = o.source_entity_id AND o.invalid_siret IS NOT TRUE
    $view$, branches[1]);
END
$migration$;
