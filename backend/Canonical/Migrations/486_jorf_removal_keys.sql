CREATE OR REPLACE FUNCTION ingestion.edition_keys(producer text, ref text, version text, digest text, url text)
RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT ingestion.document_withdrawal_keys(producer, ref, version, digest)
        || ARRAY[nullif(url, ''), legacy, original, original || ':mandates-v3', original || ':mandates-v4']
        || CASE WHEN producer = 'jorf' AND split_part(version, ':', 3) IN ('stock', 'daily', 'daily-removals')
                THEN ARRAY[split_part(legacy, ':rules:', 1),
                           split_part(legacy, ':rules:', 1) || ':rules:' || split_part(version, ':', 2)]
                ELSE ARRAY[]::text[] END
    FROM (SELECT ingestion.legacy_public_document_key(producer, ref, version, digest) AS legacy) AS supplied
    CROSS JOIN LATERAL (SELECT substring(legacy FROM '^(.+):mandates-v5$') AS original) AS historical;
$$;
