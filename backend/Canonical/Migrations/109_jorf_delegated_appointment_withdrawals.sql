-- The former graph keyed these documents by edition. Keep the keys bound to the exact
-- bytes (and, where applicable, the resource or mapping) rather than the canonical filename.
CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text, document_version text, digest text)
RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[document_key] || CASE document_source
        WHEN 'hatvp' THEN ARRAY['hatvp:' || digest || ':v2', 'hatvp:' || digest || ':v6',
                                'hatvp:' || digest || ':v7', 'hatvp:' || digest || ':v9']
        WHEN 'lobbying' THEN ARRAY['lobbying:' || digest]
        WHEN 'assemblee' THEN ARRAY['assemblee:' || digest,
                                   'assemblee:' || digest || ':mandates-v3',
                                   'assemblee:' || digest || ':mandates-v4',
                                   'assemblee:' || digest || ':mandates-v5']
        WHEN 'assemblee-archives' THEN ARRAY['assemblee-archives:' || digest || ':mandates-v1']
        WHEN 'senat' THEN ARRAY['senat:' || digest || ':mandates-v2']
        WHEN 'dila' THEN ARRAY['dila:' || digest || ':v2']
        WHEN 'assemblee-votes' THEN ARRAY['assemblee:' || digest]
        WHEN 'senat-votes' THEN ARRAY['senat:' || digest]
        WHEN 'assemblee-amendments' THEN ARRAY['assemblee-amendments:' || digest]
        WHEN 'senat-amendments' THEN ARRAY['senat-amendments:' || digest]
        WHEN 'decp' THEN ARRAY['decp:' || substring(document_version FROM
            '^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}):') || ':' || digest]
        WHEN 'entreprises' THEN ARRAY['entreprises:' || substring(document_key FROM
            '^annuaire:siren:([0-9]{9})$') || ':' || digest]
        WHEN 'recusals' THEN ARRAY['recusals:registre:' || digest]
        WHEN 'jorf' THEN ARRAY['jorf:' || digest || ':rules:7', 'jorf:' || digest || ':rules:8',
                               'jorf:' || digest || ':rules:9', 'jorf:' || digest || ':rules:10',
                               'jorf:' || digest || ':rules:11']
        ELSE ARRAY[]::text[]
    END;
$$;

-- A historical "year" withdrawal targets articles from the same stock bytes in its stated years.
CREATE OR REPLACE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:(?:[1-9]|10|11)$') AS match(parts)
        WHERE match.parts[1] = digest
          AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                                                  AND coalesce(match.parts[3], match.parts[2])::integer
    );
$$;
