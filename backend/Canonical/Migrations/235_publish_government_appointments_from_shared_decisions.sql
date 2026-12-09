-- Use the same lock order as the identity projector and earlier upgrades.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE VIEW knowledge.government_confirmed_decision_evidence AS
SELECT proof.canonical_id, proof.jorf_id, proof.hatvp_id, proof.dila_observation_id, proof.jorf_observation_id,
       proof.hatvp_observation_id, proof.hatvp_declaration_observation_id, proof.reference_id,
       proof.official_reference, proof.starts_on, proof.uses_signature
FROM (
    SELECT decision.claimant_id AS canonical_id, decision.subject_id AS hatvp_id, evidence.*,
           count(*) OVER (PARTITION BY decision.subject_id) AS proofs_for_declarant
    FROM knowledge.identity_candidate AS decision
    CROSS JOIN LATERAL (
        SELECT transition.id, transition.current_state, transition.proof_fingerprint
        FROM knowledge.identity_resolution_transition AS transition
        WHERE (transition.method, transition.rule_version, transition.claim_observation_id, transition.decision_observation_id) =
              (decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id)
        ORDER BY transition.id DESC LIMIT 1
    ) AS latest
    JOIN knowledge.government_identity_decision_evidence AS evidence ON evidence.transition_id = latest.id
    WHERE (decision.method, decision.rule_version, decision.state) = ('government_appointment', 1, 'confirmed')
      AND latest.current_state = 'confirmed'
      AND latest.proof_fingerprint = knowledge.identity_proof_fingerprint(jsonb_build_array(
          knowledge.government_identity_proof_item(
              evidence.jorf_observation_id, evidence.hatvp_observation_id, evidence.jorf_id, evidence.reference_id,
              evidence.official_reference, evidence.starts_on, evidence.uses_signature)))
) AS proof
WHERE proof.proofs_for_declarant = 1
  AND proof.canonical_id <> proof.jorf_id AND proof.canonical_id <> proof.hatvp_id AND proof.jorf_id <> proof.hatvp_id;

CREATE OR REPLACE VIEW read_model.government_identity_proof_evidence AS
SELECT proof.*, dila.locator AS dila_locator, dila.document_id AS dila_document_id,
       jorf.locator AS jorf_locator, jorf.context_locator AS jorf_context_locator, jorf.document_id AS jorf_document_id,
       hatvp.locator AS hatvp_locator, hatvp.document_id AS hatvp_document_id,
       filing.locator AS hatvp_declaration_locator
FROM knowledge.government_confirmed_decision_evidence AS proof
CROSS JOIN LATERAL (
    SELECT position.locator, position.document_id, position.document_references
    FROM read_model.position AS position
    WHERE position.observation_id = proof.dila_observation_id AND position.person_id = proof.canonical_id
      AND position.source = 'dila'
    LIMIT 1
) AS dila
CROSS JOIN LATERAL (
    SELECT decision.locator, decision.context_locator, decision.document_id
    FROM read_model.government_nominal_decision_proof AS decision
    WHERE decision.observation_id = proof.jorf_observation_id AND decision.subject_id = proof.jorf_id
    LIMIT 1
) AS jorf
CROSS JOIN LATERAL (
    SELECT position.locator, position.document_id
    FROM read_model.position AS position
    WHERE position.observation_id = proof.hatvp_observation_id AND position.person_id = proof.hatvp_id
      AND position.source = 'hatvp'
    LIMIT 1
) AS hatvp
CROSS JOIN LATERAL (
    SELECT declaration.locator
    FROM read_model.declaration AS declaration
    WHERE declaration.observation_id = proof.hatvp_declaration_observation_id AND declaration.person_id = proof.hatvp_id
      AND declaration.source = 'hatvp' AND declaration.document_id = hatvp.document_id
    LIMIT 1
) AS filing
WHERE proof.official_reference = ANY(dila.document_references)
  AND 3 = (
    SELECT count(*) FROM knowledge.source_projection AS edition
    WHERE edition.source IN ('dila', 'hatvp', 'jorf')
      AND read_model.source_edition_is_current(edition.source, edition.revision)
  )
  AND read_model.government_identity_allows_members(proof.canonical_id, proof.jorf_id, proof.hatvp_id);

CREATE OR REPLACE VIEW knowledge.government_identity_member AS
SELECT canonical_id, hatvp_id AS alias_id, hatvp_id, hatvp_declaration_observation_id AS alias_observation_id
FROM knowledge.government_confirmed_decision_evidence
UNION ALL
SELECT canonical_id, jorf_id AS alias_id, hatvp_id, jorf_observation_id AS alias_observation_id
FROM knowledge.government_confirmed_decision_evidence;

CREATE OR REPLACE FUNCTION read_model.identity_decision_ids_from(anchor uuid, cursor_id bigint)
RETURNS SETOF bigint LANGUAGE sql STABLE STRICT AS $$
    SELECT proof.decision_observation_id
    FROM knowledge.identity_publication_link AS projected
    CROSS JOIN LATERAL (
        SELECT nominal.decision_observation_id
        FROM read_model.nominal_identity_link_evidence AS nominal
        WHERE (nominal.canonical_id, nominal.alias_id) = (projected.canonical_id, projected.alias_id)
          AND nominal.decision_observation_id > cursor_id
          AND NOT read_model.identity_link_excluded(nominal.canonical_id, nominal.alias_id)
    ) AS proof
    WHERE projected.canonical_id = anchor AND projected.method = 'nominal_document'
      AND read_model.identity_link_allows_publication(projected.canonical_id, projected.alias_id)
    UNION
    SELECT proof.jorf_observation_id
    FROM knowledge.government_confirmed_decision_evidence AS stored
    CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(stored.hatvp_id) AS proof
    WHERE stored.canonical_id = anchor AND stored.jorf_observation_id > cursor_id
      AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.hatvp_id)
      AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.jorf_id)
      AND EXISTS (
          SELECT FROM (VALUES (proof.hatvp_id), (proof.jorf_id)) AS member(alias_id)
          WHERE read_model.identity_link_allows_publication(proof.canonical_id, member.alias_id)
            AND NOT EXISTS (
                SELECT FROM read_model.nominal_identity_link_evidence AS nominal
                WHERE (nominal.canonical_id, nominal.alias_id) = (proof.canonical_id, member.alias_id)
            )
      );
$$;

CREATE OR REPLACE FUNCTION knowledge.lobbying_government_anchors() RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT coalesce(jsonb_object_agg(grouped.alias_id, grouped.canonical_ids), '{}')
    FROM (
        SELECT alias.id AS alias_id, jsonb_agg(DISTINCT proof.canonical_id ORDER BY proof.canonical_id) AS canonical_ids
        FROM (SELECT DISTINCT hatvp_id FROM knowledge.government_confirmed_decision_evidence) AS declaration
        CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(declaration.hatvp_id) AS proof
        CROSS JOIN LATERAL (VALUES (proof.jorf_id), (proof.hatvp_id)) AS alias(id)
        GROUP BY alias.id
    ) AS grouped;
$$;

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.state = 'confirmed'
UNION ALL
SELECT member.canonical_id, member.alias_id, 'government_appointment'
FROM knowledge.government_identity_member AS member
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

-- Documentary evidence can add a companion beyond the candidate's subject.
-- Historical endpoints identify the aliases to refresh when the latest proof changes.
CREATE VIEW knowledge.identity_publication_companion_history AS
SELECT proof.method, proof.rule_version, proof.dila_observation_id AS claim_observation_id,
       proof.hatvp_declaration_observation_id AS decision_observation_id, filing.person_id AS subject_id,
       proof.jorf_id AS alias_id
FROM knowledge.government_identity_decision_evidence AS proof
JOIN knowledge.declaration AS filing ON filing.observation_id = proof.hatvp_declaration_observation_id;

CREATE FUNCTION knowledge.refresh_identity_proof_publication_after_write()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    changed_rows text;
    proof_alias text;
    aliases uuid[];
BEGIN
    changed_rows := CASE TG_OP
        WHEN 'INSERT' THEN 'written_identity_edges'
        WHEN 'DELETE' THEN 'previous_identity_edges'
        ELSE '(TABLE previous_identity_edges UNION ALL TABLE written_identity_edges)'
    END;
    proof_alias := CASE WHEN TG_NARGS = 3 THEN quote_ident(TG_ARGV[2]) ELSE 'NULL::uuid' END;

    EXECUTE format($query$
        WITH affected AS MATERIALIZED (
            SELECT DISTINCT method, rule_version, %I AS claim_observation_id, %I AS decision_observation_id,
                            %s AS recorded_alias
            FROM %s AS changed
        ), changed_proofs AS MATERIALIZED (
            SELECT history.* FROM affected
            JOIN knowledge.identity_publication_companion_history AS history
                USING (method, rule_version, claim_observation_id, decision_observation_id)
        ), subjects AS MATERIALIZED (
            SELECT method, rule_version, subject_id FROM changed_proofs
            UNION
            SELECT decision.method, decision.rule_version, decision.subject_id
            FROM knowledge.identity_candidate AS decision
            JOIN affected USING (method, rule_version, claim_observation_id, decision_observation_id)
            WHERE affected.recorded_alias IS NOT NULL OR EXISTS (
                SELECT FROM knowledge.identity_publication_companion_history AS history
                WHERE (history.method, history.rule_version) = (decision.method, decision.rule_version)
            )
        )
        SELECT ARRAY(
            SELECT alias_id FROM changed_proofs
            UNION
            SELECT recorded_alias FROM affected WHERE recorded_alias IS NOT NULL
            UNION
            SELECT subject_id FROM subjects
            UNION
            SELECT history.alias_id FROM subjects
            JOIN knowledge.identity_publication_companion_history AS history USING (method, rule_version, subject_id)
        )
        $query$, TG_ARGV[0], TG_ARGV[1], proof_alias, changed_rows)
    INTO aliases;

    PERFORM knowledge.refresh_identity_publication(aliases);
    RETURN NULL;
END;
$$;

DO $$
DECLARE
    backing record;
    change record;
BEGIN
    FOR backing IN SELECT * FROM (VALUES
        ('identity_candidate', 'claim_observation_id', 'decision_observation_id', NULL::text),
        ('identity_resolution_transition', 'claim_observation_id', 'decision_observation_id', NULL::text),
        ('government_identity_decision_evidence', 'dila_observation_id', 'hatvp_declaration_observation_id', 'jorf_id')
    ) AS source(table_name, claim_column, decision_column, alias_column)
    LOOP
        FOR change IN SELECT * FROM (VALUES
            ('INSERT', 'NEW TABLE AS written_identity_edges'),
            ('UPDATE', 'OLD TABLE AS previous_identity_edges NEW TABLE AS written_identity_edges'),
            ('DELETE', 'OLD TABLE AS previous_identity_edges')
        ) AS event(operation, transitions)
        LOOP
            EXECUTE format(
                'CREATE TRIGGER refresh_identity_proof_publication_%s AFTER %s ON knowledge.%I REFERENCING %s
                 FOR EACH STATEMENT EXECUTE FUNCTION knowledge.refresh_identity_proof_publication_after_write(%L, %L%s)',
                lower(change.operation), change.operation, backing.table_name, change.transitions, backing.claim_column,
                backing.decision_column, coalesce(', ' || quote_literal(backing.alias_column), '')
            );
        END LOOP;
    END LOOP;
END;
$$;

-- The preceding worker can finish its writes during a rolling upgrade.
DROP TRIGGER refresh_identity_publication_insert ON knowledge.government_identity_proof;
DROP TRIGGER refresh_identity_publication_update ON knowledge.government_identity_proof;
DROP TRIGGER refresh_identity_publication_delete ON knowledge.government_identity_proof;

SELECT knowledge.refresh_identity_publication(ARRAY(
    SELECT alias_id FROM knowledge.government_identity_member
    UNION
    SELECT alias_id FROM knowledge.identity_publication_link WHERE method = 'government_appointment'
));

-- Older decisions without an attested proof can be rebuilt from the ordinary queue.
INSERT INTO knowledge.government_identity_recheck (normalized_name)
SELECT DISTINCT name.normalized_name
FROM knowledge.government_identity_decision_name AS name
JOIN knowledge.identity_candidate AS decision USING (claim_observation_id, decision_observation_id)
WHERE (decision.method, decision.rule_version, decision.state) = ('government_appointment', 1, 'confirmed')
  AND NOT EXISTS (
      SELECT FROM knowledge.government_confirmed_decision_evidence AS proof
      WHERE (proof.dila_observation_id, proof.hatvp_declaration_observation_id) =
            (decision.claim_observation_id, decision.decision_observation_id)
  )
ON CONFLICT DO NOTHING;
