using Dapper;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Amount : une tranche ou un montant, tel que déclaré. Measure : dépenses, recettes ou budget, selon ce que l'inscrit représente.
internal sealed record RegisteredShown(Guid Id, string Number, DateShown? Since, DateOnly? Left, Reference[] Registrants, Reference[] Clients, string? Category, string? Represents, string[] Subjects,
    string? Measure, string? Amount, string? Year, string? Staff, string? FullTime, string Url, Doubt[] Doubts);
// Left : la dernière édition où figure un inscrit absent de la plus récente. Aucune pièce n'atteste sa sortie.
// Registered : l'organisme est inscrit. Served : un inscrit français le déclare comme client.
internal sealed record BrusselsShown(RegisteredShown[] Registered, RegisteredShown[] Served, FileRead[] Files);

// Ce qu'un organisme déclare au registre de transparence de l'Union européenne.
internal static class Brussels
{
    private sealed record Row(Guid Id, string Number, string? Raw, string? Category, string? Represents, string? Subjects,
        string? Costs, string? Revenue, string? Budget, string? Year, string? Staff, string? FullTime, string Url, Guid Document, bool Own, DateOnly? Left);

    internal static async Task<BrusselsShown?> ReadAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT a.id, a.record_key AS number, a.details->>'inscrit_le' AS raw,
                a.details->>'catégorie' AS category, a.details->>'représente' AS represents, a.details->>'domaines' AS subjects,
                a.details->>'dépenses' AS costs, a.details->>'recettes' AS revenue, a.details->>'budget' AS budget,
                left(a.details->>'exercice_fin', 4) AS year, a.details->>'effectif' AS staff, a.details->>'équivalent_temps_plein' AS fulltime,
                a.details->>'page' AS url, a.document_id AS document, t.own,
                CASE WHEN s.seen < (SELECT max(published_on) FROM core.document WHERE source = '{RegistreEuropeen.Id}' AND reader_version IS NOT NULL) THEN s.seen END AS "left"
            FROM (SELECT activity_id, bool_or(role = '{RegistreEuropeen.Registrant}') AS own FROM core.participation
                  WHERE org_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.org_member WHERE org_id = @id))
                    AND role IN ('{RegistreEuropeen.Registrant}', '{RegistreEuropeen.Client}') AND {Ballots.Published}
                  GROUP BY activity_id) t
            JOIN core.activity a ON a.id = t.activity_id
            CROSS JOIN LATERAL (SELECT max(last_seen) AS seen FROM core.activity WHERE source = a.source AND record_key = a.record_key) s
            ORDER BY "left" DESC NULLS FIRST, a.details->>'inscrit_le', a.record_key
            """, new { id }, cancellationToken: token))).ToArray();
        var activities = rows.Select(r => r.Id).ToArray();
        var parties = (await db.QueryAsync<(Guid Activity, string Role, Guid Id, string Name)>(new CommandDefinition($"""
            SELECT DISTINCT t.activity_id, t.role, o.id, o.name
            FROM core.participation t
            JOIN {Database.Live}.org_member k ON k.mention_id = t.org_id
            JOIN {Database.Live}.org o ON o.id = k.org_id
            WHERE t.activity_id = ANY (@activities) AND t.{Ballots.Published}
            ORDER BY o.name, o.id
            """, new { activities }, cancellationToken: token))).ToLookup(p => (p.Activity, p.Role), p => new Reference(p.Id, p.Name));
        var doubts = await Doubts.ReadAsync(db, activities, parties.SelectMany(p => p).Select(p => p.Id), token);
        var shown = rows.ToLookup(r => r.Own, r => new RegisteredShown(r.Id, r.Number, SourceDate.Parse(r.Raw) is { Value: { } day, Precision: { } precision } ? new(r.Raw, day, precision) : null, r.Left,
            [.. parties[(r.Id, RegistreEuropeen.Registrant)]], [.. parties[(r.Id, RegistreEuropeen.Client)]], r.Category, r.Represents, r.Subjects?.Split(Lobbying.Separator) ?? [],
            r.Costs is not null ? "dépenses" : r.Revenue is not null ? "recettes" : r.Budget is not null ? "budget" : null, r.Costs ?? r.Revenue ?? r.Budget,
            r.Year, r.Staff, r.FullTime, r.Url, [.. doubts[r.Id]]));
        return new([.. shown[true]], [.. shown[false]], await Amendments.FilesAsync(db, rows.Select(r => r.Document).Distinct().ToArray(), token));
    }
}
