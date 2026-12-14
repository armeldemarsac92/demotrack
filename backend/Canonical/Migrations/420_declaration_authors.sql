-- Scoped facts need a public author proof in their own batch. The profile
-- always comes from the original edition, even on a rebuild by an older reader.
CREATE FUNCTION read_model.keep_declaration_author() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT FROM knowledge.document_support s WHERE s.source = NEW.source
               AND s.person_key = NEW.external_id AND s.original_observation_id IS NOT NULL) THEN
        RETURN NULL;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER keep_declaration_author BEFORE INSERT ON read_model.projected_identity
    FOR EACH ROW WHEN (NEW.kind = 'person' AND starts_with(NEW.external_id, 'reading:')
                       AND NEW.external_id <> NEW.source_entity_id)
    EXECUTE FUNCTION read_model.keep_declaration_author();
