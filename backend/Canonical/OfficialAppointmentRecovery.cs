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

        var version = OfficialAppointments.Version;
        if (!await db.ExecuteScalarAsync<bool>(Command("""
            UPDATE operations.official_appointment_mapping SET revision = @version
            WHERE revision < @version RETURNING true
            """, new { version })))
            return;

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

        // A pending native batch will use its own receipt. Of the unscoped
        // archives, only the retained observations can still support a proof.
        var roles = await db.QueryAsync<Assignment>(Command(Assignments, new { source = DilaConnector.Source }));
        foreach (var group in roles.GroupBy(r => r.Batch))
        {
            var proofs = group.Select(r => OfficialAppointments.Assignment(r.Id, r.Holder, r.Title, r.Office,
                r.Links.Cast<string>())).OfType<AssignmentProof>().ToArray();
            await SnapshotStore.SaveAssignmentsAsync(db, tx, group.Key, proofs, token);
        }
        var acts = await db.QueryAsync<Measure>(Command(Measures, new { source = JorfConnector.Source }));
        foreach (var group in acts.GroupBy(a => a.Batch))
        {
            var proofs = group.Select(a => OfficialAppointments.Measure(a.Id, a.Holder, a.Kind, a.Excerpt,
                a.TextId, a.ArticleId, a.EffectiveOn)).OfType<AssignmentProof>().ToArray();
            await SnapshotStore.SaveAssignmentsAsync(db, tx, group.Key, proofs, token);
        }
        await db.ExecuteAsync(Command("SELECT knowledge.index_assignments(NULL, NULL)"));
        await tx.CommitAsync(token);
    }

    private sealed record Assignment(Guid Batch, string Id, string Holder, string Title, string Office, Array Links);
    private sealed record Measure(Guid Batch, string Id, string Holder, string Kind, string Excerpt, string TextId,
        string ArticleId, DateOnly? EffectiveOn);

    private const string Assignments = """
        SELECT p.batch_id AS Batch, proof.external_id AS Id,
               btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
               p.title, office.display_name AS Office, proof.document_references AS Links
        FROM ingestion.position_observation p
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
        JOIN ingestion.organization_observation office ON (office.batch_id, office.source_entity_id) = (p.batch_id, p.organization_key)
        JOIN ingestion.observation proof ON proof.id = p.observation_id
        WHERE b.source = @source AND p.position_kind = 'administrative_assignment'
          AND proof.visibility = 'public' AND cardinality(proof.document_references) > 0
          AND (b.native_publication OR EXISTS (
              SELECT FROM read_model.projected_position WHERE observation_id = p.observation_id))
        """;

    private const string Measures = """
        SELECT d.batch_id AS Batch, proof.external_id AS Id,
               btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
               d.decision_kind AS Kind, d.excerpt, d.text_id AS TextId, d.article_id AS ArticleId,
               d.effective_on AS EffectiveOn
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.batch b ON b.id = d.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (d.batch_id, d.person_key)
        JOIN ingestion.observation proof ON proof.id = d.observation_id
        WHERE b.source = @source AND proof.visibility = 'public' AND d.decision_kind IN ('nomination', 'fin_fonctions')
          AND (b.native_publication OR EXISTS (
              SELECT FROM read_model.projected_nominal_decision WHERE observation_id = d.observation_id))
        """;
}
