CREATE TABLE knowledge.hatvp_parliament_recheck (
    reference_id text UNIQUE NULLS NOT DISTINCT REFERENCES ingestion.hatvp_parliament_reference (id)
);

-- A null reference requests publication of the whole catalogue, including the initial reconciliation on upgrade.
INSERT INTO knowledge.hatvp_parliament_recheck (reference_id) VALUES (NULL);

CREATE FUNCTION knowledge.queue_hatvp_parliament_reference() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO knowledge.hatvp_parliament_recheck (reference_id) VALUES (NEW.id) ON CONFLICT DO NOTHING;
    RETURN NEW;
END;
$$;

CREATE TRIGGER hatvp_parliament_reference_publication
AFTER UPDATE OF xml_document_id, proved_at, valid_until ON ingestion.hatvp_parliament_reference
FOR EACH ROW WHEN ((OLD.xml_document_id, OLD.proved_at, OLD.valid_until)
                  IS DISTINCT FROM (NEW.xml_document_id, NEW.proved_at, NEW.valid_until))
EXECUTE FUNCTION knowledge.queue_hatvp_parliament_reference();

CREATE FUNCTION knowledge.queue_hatvp_parliament_catalogue() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' OR OLD.document_id IS DISTINCT FROM NEW.document_id THEN
        INSERT INTO knowledge.hatvp_parliament_recheck (reference_id) VALUES (NULL) ON CONFLICT DO NOTHING;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER hatvp_parliament_catalogue_publication
AFTER INSERT OR UPDATE OF document_id ON ingestion.hatvp_parliament_index
FOR EACH ROW EXECUTE FUNCTION knowledge.queue_hatvp_parliament_catalogue();

CREATE FUNCTION knowledge.hatvp_parliament_reference_subjects(reference_ids text[])
RETURNS SETOF uuid LANGUAGE sql STABLE STRICT AS $$
    WITH touched_tuples AS MATERIALIZED (
        -- A check can move a reference to another declarant before the next publication.
        SELECT DISTINCT xml.declaration_id, xml.declaration_version
        FROM ingestion.hatvp_parliament_xml_proof AS xml WHERE xml.reference_id = ANY(reference_ids)
    ), related_references AS MATERIALIZED (
        SELECT DISTINCT xml.reference_id FROM touched_tuples
        JOIN ingestion.hatvp_parliament_xml_proof AS xml USING (declaration_id, declaration_version)
    )
    SELECT mapped.person_id
    FROM ingestion.current_hatvp_parliament_export AS export
    JOIN ingestion.declaration_observation AS filing ON filing.batch_id = export.batch_id
    JOIN touched_tuples AS tuple ON (tuple.declaration_id, tuple.declaration_version) =
                                  (filing.provider_id, filing.provider_version)
    JOIN knowledge.declaration AS mapped ON mapped.observation_id = filing.observation_id
    UNION
    SELECT published.alias_id FROM knowledge.hatvp_parliament_identity_link AS published
    JOIN related_references USING (reference_id)
    UNION
    SELECT decision.subject_id FROM knowledge.identity_candidate AS decision
    WHERE (decision.method, decision.rule_version) = ('exact_hatvp_parliament_declaration', 1)
      AND decision.state <> 'superseded'
      AND (decision.reference_id IN (SELECT reference_id FROM related_references) OR EXISTS (
          SELECT FROM knowledge.hatvp_parliament_decision_evidence AS proof
          JOIN related_references USING (reference_id)
          WHERE (proof.canonical_observation_id, proof.alias_observation_id) =
                (decision.claim_observation_id, decision.decision_observation_id)
      ));
$$;
