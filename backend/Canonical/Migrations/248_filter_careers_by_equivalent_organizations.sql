CREATE FUNCTION read_model.organization_filter_ids(target_org uuid) RETURNS uuid[]
LANGUAGE sql STABLE STRICT AS $$
    WITH anchor AS MATERIALIZED (
        SELECT coalesce(read_model.equivalent_organization_anchor(target_org), target_org) AS id
    )
    SELECT ARRAY(
        SELECT anchor.id FROM anchor
        UNION ALL
        SELECT member.id FROM anchor CROSS JOIN LATERAL read_model.equivalent_organization_members(anchor.id) AS member(id)
    );
$$;

-- Keep the existing career selection and documentary checks. Expand the
-- requested organization once in each function before testing source IDs.
DO $$
DECLARE
    reader record;
    original text;
    updated text;
    comparison constant text := 'organization_id = target_org';
BEGIN
    FOR reader IN
        SELECT * FROM (VALUES
            ('read_model.search_careers(text,text,text,text,text,text,uuid,date,date,uuid,integer)'::regprocedure, 1),
            ('read_model.career_pair(uuid,text,text,text,text,text,uuid,date,date)'::regprocedure, 3)
        ) AS readers(signature, comparisons)
    LOOP
        original := pg_get_functiondef(reader.signature);
        IF length(original) - length(replace(original, comparison, '')) <> reader.comparisons * length(comparison)
           OR length(original) - length(replace(original, E'DECLARE\n', '')) <> length(E'DECLARE\n') THEN
            RAISE EXCEPTION 'Unexpected organization filter in %', reader.signature;
        END IF;
        updated := replace(original, E'DECLARE\n',
            E'DECLARE\n    target_organizations uuid[] := read_model.organization_filter_ids(target_org);\n');
        updated := replace(updated, comparison, 'organization_id = ANY(target_organizations)');
        EXECUTE updated;
    END LOOP;
END;
$$;
