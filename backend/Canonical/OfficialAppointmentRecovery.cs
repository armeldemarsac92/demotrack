using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class OfficialAppointmentRecovery
{
    internal static async Task ApplyAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

        if (await db.ExecuteScalarAsync<bool>(Command("""
            UPDATE operations.official_appointment_mapping SET spans_mapped = true
            WHERE NOT spans_mapped RETURNING true
            """)))
            await RecoverSpansAsync(db, tx, token);

        var version = OfficialAppointments.Version;
        if (!await db.ExecuteScalarAsync<bool>(Command("""
            UPDATE operations.official_appointment_mapping SET revision = @version
            WHERE revision < @version RETURNING true
            """, new { version })))
        {
            await tx.CommitAsync(token);
            return;
        }

        var offices = await db.QueryAsync<(long Id, string Name)>(Command("""
            SELECT o.observation_id, o.display_name
            FROM ingestion.organization_observation o
            JOIN ingestion.batch b ON b.id = o.batch_id
            WHERE b.source = @source
            """, new { source = DilaConnector.Source }));
        var variants = offices.Select(o => new { o.Id, Key = ObservationNames.InstitutionalVariant(o.Name) }).ToArray();
        await db.ExecuteAsync(Command("""
            UPDATE ingestion.organization_observation o SET institution_key = v.key
            FROM unnest(@ids::bigint[], @keys::text[]) v(id, key)
            WHERE o.observation_id = v.id AND o.institution_key IS DISTINCT FROM v.key
            """, new { ids = variants.Select(o => o.Id).ToArray(), keys = variants.Select(o => o.Key).ToArray() }));

        // Scoped editions plus the latest unscoped edition may still be
        // awaiting their first delivery. A displaced reading can become
        // public again after a correction, without a new delivery.
        var rejected = new List<long>();
        var roles = await db.QueryAsync<Assignment>(Command(Assignments, new { source = DilaConnector.Source }));
        foreach (var group in roles.GroupBy(r => r.Batch))
            await ReviseAsync(group.Key, group.Select(r => (r.Observation, OfficialAppointments.Assignment(
                r.Id, r.Holder, r.Title, r.Office, r.Links.Cast<string>()))));

        var acts = await db.QueryAsync<Measure>(Command(Measures, new { source = JorfConnector.Source }));
        foreach (var group in acts.GroupBy(a => a.Batch))
            await ReviseAsync(group.Key, group.Select(a => (a.Observation, OfficialAppointments.Measure(
                a.Id, a.Holder, a.Kind, a.Excerpt, a.TextId, a.ArticleId, a.EffectiveOn))));

        // Only a deterministic rereading of the same stored piece can disprove
        // its earlier mapping. An unexamined observation keeps its support.
        if (rejected.Count != 0)
            await db.ExecuteAsync(Command("""
                DELETE FROM ingestion.assignment_proof
                WHERE version < @version AND observation_id = ANY(@ids)
                """, new { version, ids = rejected.ToArray() }));
        await db.ExecuteAsync(Command("SELECT knowledge.index_assignments(NULL, NULL)"));
        await tx.CommitAsync(token);

        async Task ReviseAsync(Guid batch, IEnumerable<(long Observation, AssignmentProof? Proof)> readings)
        {
            var accepted = new List<AssignmentProof>();
            foreach (var (observation, proof) in readings)
                if (proof is null)
                    rejected.Add(observation);
                else
                    accepted.Add(proof);
            await SnapshotStore.SaveAssignmentsAsync(db, tx, batch, accepted, token);
        }
    }

    // Reuse the two immutable answers, including their original excerpts.
    // Reapply any previously received refusal in the same transaction.
    private static async Task RecoverSpansAsync(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
    {
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT true FROM ingestion.source WHERE key = @source FOR NO KEY UPDATE
            """, new { source = JorfConnector.Source }, tx, cancellationToken: token)))
            return;
        var candidates = await db.QueryAsync<(long Id, Guid Batch, string Line, string Answer, string Proposal, string Raw)>(
            new CommandDefinition("""
                SELECT n.observation_id, n.batch_id, n.excerpt, positive.anchored_facts::text, normalized.response_json, raw.anchored_facts::text
                FROM ingestion.nominal_decision_observation n
                JOIN knowledge.document_analysis_binding proof ON proof.binding_id = n.review_binding_id
                JOIN knowledge.document_analysis_binding reading ON reading.binding_id = n.analysis_binding_id
                    AND reading.input_document_id = proof.input_document_id
                JOIN knowledge.document_analysis_attempt positive ON positive.id = proof.attempt_id
                JOIN knowledge.document_analysis_attempt normalized ON normalized.id = reading.attempt_id
                JOIN ingestion.available_document_reading d ON d.id = reading.input_document_id
                JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id, raw.facts_sha256) =
                    (d.id, normalized.raw_attempt_id, normalized.raw_facts_sha256)
                WHERE n.decision_kind = 'nomination' AND n.assignment_span IS NULL
                  AND proof.kind = @source AND reading.kind = @source
                  AND proof.withdrawn_at IS NULL AND reading.withdrawn_at IS NULL
                  AND positive.payload_redacted_at IS NULL AND normalized.payload_redacted_at IS NULL
                  AND positive.anchored_facts->0->>'objet' IS NOT NULL
                  AND normalized.response_json IS NOT NULL
                FOR SHARE OF proof, reading, positive, normalized, raw
                """, new { source = JorfConnector.Source }, tx, cancellationToken: token));
        var affected = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            if (JsonSerializer.Deserialize<DecisionReview[]>(candidate.Answer, JsonSerializerOptions.Web) is not [var review])
                continue;
            var raw = JsonSerializer.Deserialize<RawFact[]>(candidate.Raw)!;
            var labels = DocumentExtraction.Proposals(candidate.Proposal, raw);
            if (JorfReading.ConfirmAppointment(review, candidate.Line, labels, raw)?.Objet is not { } assignment ||
                assignment == review.Objet)
                continue;
            var literal = JorfConnector.CabinetLine(assignment);
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.nominal_decision_observation
                SET assignment_span = ingestion.cited_span(excerpt, @literal)
                WHERE observation_id = @Id
                """, new { candidate.Id, literal }, tx, cancellationToken: token));
            affected.Add(candidate.Batch);
        }
        foreach (var batch in affected)
            await db.ExecuteAsync(new CommandDefinition("SELECT ingestion.apply_jorf_changes(@batch)",
                new { batch }, tx, cancellationToken: token));
    }

    private sealed record Assignment(Guid Batch, long Observation, string Id, string Holder, string Title, string Office, Array Links);
    private sealed record Measure(Guid Batch, long Observation, string Id, string Holder, string Kind, string Excerpt, string TextId,
        string ArticleId, DateOnly? EffectiveOn);

    private const string Assignments = """
        SELECT p.batch_id AS Batch, proof.id AS Observation, proof.external_id AS Id,
               btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
               p.title, office.display_name AS Office, proof.document_references AS Links
        FROM ingestion.position_observation p
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
        JOIN ingestion.organization_observation office ON (office.batch_id, office.source_entity_id) = (p.batch_id, p.organization_key)
        JOIN ingestion.observation proof ON proof.id = p.observation_id
        WHERE b.source = @source AND p.position_kind = 'administrative_assignment'
          AND proof.visibility = 'public' AND cardinality(proof.document_references) > 0
          AND btrim(p.title) <> '' AND btrim(office.display_name) <> ''
          AND btrim(proof.locator) <> '' AND btrim(concat_ws(' ', holder.given_name, holder.family_name)) <> ''
          AND (b.native_publication OR b.revision = (
              SELECT max(revision) FROM ingestion.batch WHERE source = @source AND publication_scope = ''
          ) OR EXISTS (
              SELECT FROM read_model.projected_position WHERE observation_id = p.observation_id))
        """;

    private const string Measures = """
        SELECT d.batch_id AS Batch, proof.id AS Observation, proof.external_id AS Id,
               btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
               d.decision_kind AS Kind, d.excerpt, d.text_id AS TextId, d.article_id AS ArticleId,
               d.effective_on AS EffectiveOn
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.batch b ON b.id = d.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (d.batch_id, d.person_key)
        JOIN ingestion.observation proof ON proof.id = d.observation_id
        WHERE b.source = @source AND proof.visibility = 'public' AND d.decision_kind IN ('nomination', 'fin_fonctions')
          AND btrim(d.excerpt) <> '' AND btrim(d.text_id) <> '' AND btrim(d.article_id) <> ''
          AND btrim(proof.locator) <> '' AND btrim(concat_ws(' ', holder.given_name, holder.family_name)) <> ''
          AND (b.native_publication OR b.revision = (
              SELECT max(revision) FROM ingestion.batch WHERE source = @source AND publication_scope = ''
          ) OR EXISTS (
              SELECT FROM read_model.projected_nominal_decision WHERE observation_id = d.observation_id)
              OR d.observation_id IN (SELECT observation_id FROM ingestion.displaced_nominal_decision))
        """;
}
