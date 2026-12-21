-- Block spellings before comparing them. One edit leaves a prefix or
-- suffix intact. Probe both lengths to cover insertions and deletions.
CREATE FUNCTION knowledge.person_name_blocks(name text) RETURNS text[]
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[
        'first:' || left(label, (length(label) - 1) / 2),
        'last:' || right(label, (length(label) - 1) / 2),
        'first:' || left(label, (length(label) - 2) / 2),
        'last:' || right(label, (length(label) - 2) / 2),
        'ends:' || split_part(name, ' ', 1) || ' ' || split_part(name, ' ', -1),
        'pieces:' || (SELECT string_agg(piece, ' ' ORDER BY piece COLLATE "C")
                      FROM unnest(string_to_array(name, ' ')) AS parts(piece))
    ]
    FROM (SELECT replace(name, ' ', '') AS label) AS compact;
$$;

CREATE INDEX person_name_blocks ON read_model.projected_identity
    USING gin (knowledge.person_name_blocks(normalized_name)) WHERE kind = 'person';

-- Finish any interrupted page and schedule a complete audit under the new rule.
ALTER TABLE knowledge.identity_candidate_review ADD COLUMN rule_version integer NOT NULL DEFAULT 1;
UPDATE knowledge.identity_audit_cursor SET inputs = NULL;
