using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class GovernmentIdentityDependencies(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    // Holder names are the common dependency of the reference and day blocks.
    // All spelling keys carried by the same endpoint must move together, since
    // competition can also come from a different appointment of that endpoint.
    internal async Task<(string[] Names, Guid[] ArchivedHolders)> LockAsync(ProjectionChange? change)
    {
        Task<Dependencies> ReadAsync() => db.QuerySingleAsync<Dependencies>(new CommandDefinition(
            change is null ? Recover : Find, change, tx, cancellationToken: token));

        var dependencies = await ReadAsync();
        const string point = "government_dependencies";
        while (dependencies.Names.Length > 0 || dependencies.Blocks.Length > 0)
        {
            var lockedNames = dependencies.Names.ToHashSet(StringComparer.Ordinal);
            var lockedBlocks = dependencies.Blocks.ToHashSet();
            await tx.SaveAsync(point, token);
            // Every counted representative can affect the overflow limit, even
            // if it cannot be one of the three proofs. Serialize those changes
            // by exact block, without spending advisory lock slots on large lots.
            // ON CONFLICT locks the existing row even when no update is needed.
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.government_block_lock(key)
                SELECT key FROM unnest(@Blocks) key ORDER BY key
                ON CONFLICT (key) DO UPDATE SET key = excluded.key WHERE false
                """, dependencies, tx, cancellationToken: token));
            await db.ExecuteAsync(new CommandDefinition("""
                SELECT pg_advisory_xact_lock(key)
                FROM (SELECT DISTINCT hashtextextended(name, 517) AS key FROM unnest(@Names) name) keys
                ORDER BY key
                """, dependencies, tx, cancellationToken: token));
            // Publications can introduce another spelling or an appointment
            // for a changed block. Reacquire the complete set in the same order.
            dependencies = await ReadAsync();
            if (dependencies.Names.All(lockedNames.Contains) && dependencies.Blocks.All(lockedBlocks.Contains))
            {
                await tx.ReleaseAsync(point, token);
                return (dependencies.Names, dependencies.ArchivedHolders);
            }
            await tx.RollbackAsync(point, token);
            await tx.ReleaseAsync(point, token);
        }
        return ([], dependencies.ArchivedHolders);
    }

    private sealed class Dependencies
    {
        public string[] Names { get; set; } = [];
        public long[] Blocks { get; set; } = [];
        public Guid[] ArchivedHolders { get; set; } = [];
    }

    // These are prospective dependencies, including unpublished and replaced
    // appointments. Actual proof admissibility belongs to the projection.
    private const string RawAppointments = """
        raw_appointments AS MATERIALIZED (
            SELECT a.*, person.normalized_name
            FROM ingestion.nominal_decision_observation a
            JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (a.batch_id, a.person_key)
            WHERE (a.government_role IS NOT NULL OR a.government_capacity IS NOT NULL) AND a.decision_kind = 'nomination'
              AND a.signed_on IS NOT NULL AND a.text_id <> '' AND a.article_id <> ''
              AND EXISTS (SELECT FROM knowledge.government_appointment_reference(a.identifier_authority, a.text_id, a.article_id))
        )
        """;

    private const string Recover = """
        WITH RECURSIVE
        """ + "\n" + RawAppointments + "\n" + """
        , historical AS (
            SELECT * FROM knowledge.archived_government_dependency
        ), changed_blocks AS (
            SELECT NULL::text AS name, NULL::text AS kind, NULL::text AS value WHERE false
        ), seeds AS (
            SELECT normalized_name FROM raw_appointments
            UNION
            SELECT holder_name FROM knowledge.government_dossier_resolution WHERE retired_at IS NULL
        )
        """ + "\n" + NamesAndBlocks;

    // Include raw, replaced and withdrawn proofs in the selection. Actual
    // admissibility is checked only after acquiring the dependency locks.
    private const string Find = """
        WITH RECURSIVE inputs AS NOT MATERIALIZED (
            SELECT id AS observation_id, batch_id FROM ingestion.observation
            WHERE kind IN ('person', 'organization', 'position', 'nominal_decision', 'declaration')
        ),
        """ + "\n" + ProjectionChange.ChangedObservations + "\n" + """
        ,
        """ + "\n" + RawAppointments + "\n" + """
        , withdrawn_documents AS MATERIALIZED (
            SELECT d.id, d.analysis_input FROM withdrawals w
            JOIN ingestion.document d ON d.source = w.source AND w.external_id = ANY(d.withdrawal_keys)
            WHERE w.scope = 'document'
        ), touched_batches AS MATERIALIZED (
            SELECT b.id FROM ingestion.batch b
            WHERE @Scope::text IS NULL AND (b.id = ANY(@Batches) OR b.source = @Source)
            UNION
            SELECT b.id FROM withdrawn_documents doc JOIN ingestion.batch b ON b.document_id = doc.id
            UNION
            SELECT b.id FROM knowledge.document_analysis_binding binding
            JOIN ingestion.batch b ON b.id = binding.admitted_batch_id
            WHERE binding.changed_in = pg_current_xact_id_if_assigned()
        ), touched AS MATERIALIZED (
            SELECT DISTINCT id FROM changed
        ), changed_people AS MATERIALIZED (
            SELECT p.observation_id, p.batch_id, p.source_entity_id
            FROM touched c JOIN ingestion.person_observation p ON p.observation_id = c.id
            UNION
            SELECT p.observation_id, p.batch_id, p.source_entity_id
            FROM touched c JOIN ingestion.declaration_observation f ON f.observation_id = c.id
            JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (f.batch_id, f.person_key)
        ), owners AS MATERIALIZED (
            SELECT e.entity_id FROM changed_people c JOIN knowledge.identity_evidence e USING (observation_id)
            UNION
            SELECT person.id FROM withdrawals w
            JOIN knowledge.identity person ON (person.source, person.kind, person.source_entity_id) =
                (w.source, 'person', substr(w.external_id, length('canonical:person:') + 1))
            WHERE w.scope = 'observation' AND starts_with(w.external_id, 'canonical:person:')
            UNION
            SELECT e.entity_id FROM touched c JOIN ingestion.organization_observation org ON org.observation_id = c.id
            JOIN knowledge.identity_evidence e USING (observation_id)
            UNION
            SELECT endpoint.id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
            WHERE d.changed_in = pg_current_xact_id_if_assigned() AND d.method NOT IN ('mandate_summary', 'named_document_citation')
        ), objects AS MATERIALIZED (
            SELECT a.text_id AS text_id, a.article_id AS article_id
            FROM touched t JOIN ingestion.nominal_decision_observation a ON a.observation_id = t.id
            UNION
            SELECT a.text_id, a.article_id FROM touched_batches b JOIN ingestion.nominal_article_scope a ON a.batch_id = b.id
            UNION
            SELECT a.text_id, NULL FROM touched_batches b JOIN ingestion.nominal_text_scope a ON a.batch_id = b.id
            UNION
            SELECT CASE WHEN a.object_kind <> 'article' THEN a.object_id END,
                   CASE WHEN a.object_kind = 'article' THEN a.object_id END
            FROM touched_batches b JOIN ingestion.jorf_removed_nominal_object a ON a.batch_id = b.id
            UNION
            SELECT doc.analysis_input ->> 'TextId', doc.analysis_input ->> 'ArticleId' FROM withdrawn_documents doc
            UNION
            SELECT a.text_id, a.article_id FROM knowledge.document_analysis_binding binding
            JOIN ingestion.nominal_article_scope a ON a.timing_reviews @> ARRAY[binding.binding_id]
            WHERE binding.changed_in = pg_current_xact_id_if_assigned() AND cardinality(a.timing_reviews) > 0
            UNION
            SELECT reference.text_id, reference.article_id FROM withdrawals w
            CROSS JOIN LATERAL knowledge.government_withdrawal_reference(w.external_id) reference
            WHERE w.scope = 'document'
        ), acts AS MATERIALIZED (
            SELECT text_id FROM objects WHERE text_id IS NOT NULL
            UNION
            SELECT a.text_id FROM objects o JOIN ingestion.nominal_article_scope a ON a.article_id = o.article_id
            UNION
            SELECT a.text_id FROM objects o JOIN ingestion.nominal_decision_observation a ON a.article_id = o.article_id
        ), historical AS (
            SELECT h.* FROM knowledge.archived_government_dependency h
            WHERE h.text_id IN (SELECT text_id FROM acts)
               OR h.assignment_id IN (SELECT id FROM touched)
               OR h.appointment_id IN (SELECT id FROM touched)
               OR h.mandate_id IN (SELECT id FROM touched)
               OR h.filing_id IN (SELECT id FROM touched)
               OR h.canonical_id IN (SELECT entity_id FROM owners)
               OR h.appointed_id IN (SELECT entity_id FROM owners)
               OR h.declarant_id IN (SELECT entity_id FROM owners)
        ), appointments AS MATERIALIZED (
            SELECT a.normalized_name FROM acts
            JOIN raw_appointments a USING (text_id)
            UNION
            SELECT a.normalized_name FROM changed_people person
            JOIN raw_appointments a ON (a.batch_id, a.person_key) = (person.batch_id, person.source_entity_id)
            UNION
            SELECT a.normalized_name FROM owners owner
            JOIN read_model.projected_nominal_decision d ON d.subject_id = owner.entity_id
            JOIN raw_appointments a USING (observation_id)
        ), positions AS MATERIALIZED (
            SELECT p.observation_id FROM touched t JOIN ingestion.position_observation p ON p.observation_id = t.id
            UNION
            SELECT p.observation_id FROM changed_people person
            JOIN ingestion.position_observation p ON (p.batch_id, p.person_key) = (person.batch_id, person.source_entity_id)
            UNION
            SELECT p.observation_id FROM touched t JOIN ingestion.organization_observation org ON org.observation_id = t.id
            JOIN ingestion.position_observation p ON (p.batch_id, p.organization_key) = (org.batch_id, org.source_entity_id)
            UNION
            SELECT p.observation_id FROM owners owner
            JOIN read_model.projected_position p ON p.person_id = owner.entity_id
            UNION
            SELECT p.observation_id FROM owners owner
            JOIN read_model.projected_position p ON p.organization_id = owner.entity_id
        ), position_proofs AS MATERIALIZED (
            SELECT proof.* FROM positions selected
            CROSS JOIN LATERAL (
                -- Each observation and holder key is unique. Look up only the
                -- affected positions instead of scanning all retained editions.
                SELECT p.observation_id, p.effective_from, source.document_references,
                       person.normalized_name, endpoint.person_id
                FROM ingestion.position_observation p
                JOIN ingestion.observation source ON source.id = p.observation_id
                JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (p.batch_id, p.person_key)
                LEFT JOIN knowledge.position endpoint ON endpoint.observation_id = p.observation_id
                WHERE p.observation_id = selected.observation_id AND p.temporal_status <> 'planned'
                  AND (p.effective_from IS NOT NULL OR cardinality(source.document_references) > 0)
                LIMIT 1
            ) proof
        ), position_holders AS MATERIALIZED (
            SELECT observation_id, normalized_name AS name FROM position_proofs WHERE normalized_name <> ''
            UNION
            SELECT p.observation_id, person.normalized_name
            FROM position_proofs p
            JOIN knowledge.identity_evidence e ON e.entity_id = p.person_id
            JOIN ingestion.person_observation person ON person.observation_id = e.observation_id
            WHERE person.normalized_name <> ''
        ), changed_blocks AS MATERIALIZED (
            -- Old editions no longer have index rows. Reconstruct their exact
            -- day and reference keys from the stored observations and spellings.
            SELECT holder.name, 'holder-day' AS kind, jsonb_build_array(holder.name, p.effective_from)::text AS value
            FROM position_proofs p JOIN position_holders holder USING (observation_id)
            WHERE p.effective_from IS NOT NULL
            UNION
            SELECT holder.name, 'holder-reference', jsonb_build_array(holder.name, reference)::text
            FROM position_proofs p JOIN position_holders holder USING (observation_id)
            CROSS JOIN LATERAL unnest(p.document_references) reference
            WHERE knowledge.is_government_appointment_reference(reference)
            UNION
            SELECT e.block_value::jsonb ->> 0, e.block_kind, e.block_value
            FROM position_proofs p JOIN knowledge.reconciliation_candidate_evidence e USING (observation_id)
            WHERE (e.visibility_scope, e.target_kind) = ('public', 'episode') AND
                (e.block_kind = 'holder-day' OR (e.block_kind = 'holder-reference' AND
                    knowledge.is_government_appointment_reference(e.block_value::jsonb ->> 1)))
        ), seeds AS MATERIALIZED (
            SELECT normalized_name FROM appointments
            UNION
            -- Every position matching these exact blocks can affect the
            -- candidate limit. Only a typed appointment makes it a name-level
            -- dependency; the block lock also covers its first arrival.
            SELECT block.name FROM changed_blocks block
            JOIN raw_appointments appointment ON appointment.normalized_name = block.name
            WHERE (block.kind = 'holder-day' AND block.value =
                       jsonb_build_array(block.name, coalesce(appointment.effective_on, appointment.signed_on))::text)
               OR (block.kind = 'holder-reference' AND EXISTS (
                   SELECT FROM knowledge.government_appointment_reference(appointment.identifier_authority,
                       appointment.text_id, appointment.article_id) reference
                   WHERE block.value = jsonb_build_array(block.name, reference)::text))
            UNION
            SELECT d.holder_name FROM touched t
            JOIN knowledge.government_dossier_resolution d ON d.support_ids @> ARRAY[t.id] AND d.retired_at IS NULL
            UNION
            SELECT d.holder_name FROM owners owner
            JOIN knowledge.government_dossier_resolution d ON owner.entity_id IN (d.canonical_id, d.appointed_id, d.declarant_id)
            WHERE d.retired_at IS NULL
            UNION
            SELECT d.holder_name FROM objects o
            JOIN knowledge.government_dossier_resolution d ON d.silent_act_articles @> ARRAY[o.article_id] AND d.retired_at IS NULL
        )
        """ + "\n" + NamesAndBlocks;

    private const string NamesAndBlocks = """
        , names(name) AS (
            SELECT normalized_name FROM seeds WHERE normalized_name <> ''
            UNION
            SELECT other.normalized_name FROM names previous
            CROSS JOIN LATERAL (
                SELECT evidence.entity_id FROM ingestion.person_observation person
                JOIN knowledge.identity_evidence evidence USING (observation_id)
                WHERE person.normalized_name = previous.name
                UNION
                SELECT endpoint.id FROM knowledge.government_dossier_resolution d
                CROSS JOIN LATERAL (VALUES (d.canonical_id), (d.appointed_id), (d.declarant_id)) endpoint(id)
                WHERE d.retired_at IS NULL AND d.holder_name = previous.name
            ) owner
            CROSS JOIN LATERAL (
                SELECT person.normalized_name FROM knowledge.identity_evidence e
                JOIN ingestion.person_observation person USING (observation_id)
                WHERE e.entity_id = owner.entity_id
                UNION
                SELECT d.holder_name FROM knowledge.government_dossier_resolution d
                WHERE d.retired_at IS NULL AND owner.entity_id IN (d.canonical_id, d.appointed_id, d.declarant_id)
            ) other
            WHERE other.normalized_name <> ''
        )
        , blocks AS (
            SELECT kind, value FROM changed_blocks
            UNION
            SELECT 'holder-day', jsonb_build_array(name, coalesce(a.effective_on, a.signed_on))::text
            FROM names JOIN raw_appointments a ON a.normalized_name = names.name
            UNION
            SELECT 'holder-reference', jsonb_build_array(name, reference)::text
            FROM names JOIN raw_appointments a ON a.normalized_name = names.name
            CROSS JOIN LATERAL knowledge.government_appointment_reference(a.identifier_authority, a.text_id, a.article_id) reference
        )
        SELECT ARRAY(SELECT name FROM names ORDER BY name) AS Names,
               ARRAY(SELECT DISTINCT hashtextextended(kind || value, 517) AS key FROM blocks ORDER BY key) AS Blocks,
               ARRAY(SELECT DISTINCT member.id FROM historical h
                     CROSS JOIN LATERAL (VALUES (h.canonical_id), (h.appointed_id), (h.declarant_id)) member(id)) AS ArchivedHolders
        """;
}
