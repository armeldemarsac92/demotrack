using Dapper;
using Demotrack.Ingestion;
using Npgsql;
using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

// Normalize each observation separately. Only the common selector compares holders.
internal static class DocumentedAssignments
{
    internal static async Task IndexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? batch,
        Guid? previous, CancellationToken token)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, transaction, cancellationToken: token);
        var roles = await connection.QueryAsync<Assignment>(Command("""
            SELECT p.observation_id AS Id, btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
                   p.title, office.display_name AS Office, proof.document_references AS Links
            FROM ingestion.position_observation p
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
            JOIN ingestion.organization_observation office ON (office.batch_id, office.source_entity_id) = (p.batch_id, p.organization_key)
            JOIN ingestion.observation proof ON proof.id = p.observation_id
            WHERE (p.batch_id = @batch OR (CAST(@batch AS uuid) IS NULL AND EXISTS (
                SELECT FROM read_model.projected_position WHERE observation_id = p.observation_id)))
              AND p.position_kind = 'administrative_assignment'
              AND p.temporal_status = 'observed_current' AND proof.assertion_kind = 'official_record'
              AND cardinality(proof.document_references) > 0 AND proof.visibility = 'public'
              AND proof.observed_on IS NOT NULL AND btrim(proof.locator) <> ''
            """, new { batch }));
        var acts = await connection.QueryAsync<Measure>(Command("""
            SELECT d.observation_id AS Id, btrim(concat_ws(' ', holder.given_name, holder.family_name)) AS Holder,
                   d.decision_kind AS Kind, d.excerpt, d.text_id AS TextId, d.article_id AS ArticleId,
                   d.effective_on AS EffectiveOn
            FROM ingestion.nominal_decision_observation d
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (d.batch_id, d.person_key)
            JOIN ingestion.observation proof ON proof.id = d.observation_id
            WHERE (d.batch_id = @batch OR (CAST(@batch AS uuid) IS NULL AND EXISTS (
                SELECT FROM read_model.projected_nominal_decision WHERE observation_id = d.observation_id)))
              AND d.decision_kind IN ('nomination', 'fin_fonctions')
              AND proof.visibility = 'public' AND proof.assertion_kind = 'official_decision'
              AND btrim(d.excerpt) <> '' AND btrim(proof.locator) <> ''
            """, new { batch }));

        var inputs = new List<object>();
        void Add(long id, string name, string role, string[] refs, string target)
        {
            var holder = JorfAppointmentEvidence.Holder(name);
            if (holder.Length == 0 || refs.Length == 0)
                return;
            // Keep the entire normalized title in the comparison, regardless of index entry size.
            var office = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new[] { holder, role })));
            inputs.Add(new { Id = id, office, refs, target });
        }

        foreach (var row in roles)
        {
            if (JorfAppointmentEvidence.Assignment(row.Title, row.Office) is not { } role)
                continue;
            var refs = row.Links.Cast<string>().Select(OfficialActReference.Read).OfType<string>().Distinct().ToArray();
            Add(row.Id, row.Holder, role, refs, "assignment");
        }
        foreach (var row in acts)
        {
            var end = row.Kind == "fin_fonctions";
            if (!OfficialActReference.ValidIds(row.TextId, row.ArticleId) ||
                JorfAppointmentEvidence.Measure(row.Excerpt, row.Holder, row.Kind) is not { } clause ||
                clause.EffectiveDate != row.EffectiveOn)
                continue;
            var refs = end ? new[] { "" } : [row.TextId, row.ArticleId, row.TextId + "#" + row.ArticleId];
            Add(row.Id, row.Holder, clause.Role, refs, end ? "assignment-end" : "appointment");
        }

        if (inputs.Count != 0 || previous is not null)
            await connection.ExecuteAsync(Command("SELECT knowledge.index_assignments(@batch, @previous, @inputs::json)",
                new { batch, previous, inputs = JsonSerializer.Serialize(inputs) }));
    }

    private sealed record Assignment(long Id, string Holder, string Title, string Office, Array Links);
    private sealed record Measure(long Id, string Holder, string Kind, string Excerpt, string TextId, string ArticleId,
        DateOnly? EffectiveOn);
}
