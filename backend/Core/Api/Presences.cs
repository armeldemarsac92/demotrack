using Dapper;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

internal sealed record PresenceShown(Guid Id, string Title, DateShown? Date, string Presence, Reference? Body, string Source);
// Id : la ligne de cette personne dans la liste.
// Present, Excused, Absent : ce que disent les listes publiées. Held : les réunions tenues par les mêmes organes entre la première et la dernière liste. Listed : celles dont la liste est publiée.
internal sealed record PresencesShown(string Name, long Total, long Present, long Excused, long Absent, long Held, long Listed, PresenceShown[] Items, FileRead[] Files);

// Les réunions où la liste publiée nomme une personne, de la plus récente à la plus ancienne. Sans liste publiée, rien n'est dit.
internal static class Presences
{
    private static readonly string Roles = $"'{Participation.Present}', '{Participation.Excused}', '{Participation.Absent}'";

    private sealed record Row(long Total, long Present, long Excused, long Absent, long Held, long Listed, Array? Documents, Guid? Id, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string Role, string Source, Guid? BodyId, string? Body);

    internal static async Task<PresencesShown?> ReadAsync(NpgsqlConnection db, Guid asked, Wanted wanted, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED ({Votes.Taken(Roles)}),
            met AS MATERIALIZED (SELECT t.id, a.record_key, a.title, a.starts_raw, a.starts_on, a.starts_precision, a.source, a.details, t.role, (SELECT b.org_id FROM core.participation b WHERE b.activity_id = a.id AND b.role = '{ReunionsAssemblee.Body}' LIMIT 1) AS body
                FROM taken t JOIN core.activity a ON a.id = t.activity_id),
            matched AS MATERIALIZED (SELECT * FROM met WHERE {Wanted.Matches($"concat_ws(' ', title, details->>'{ReunionsAssemblee.Agenda}')", "starts_on")}),
            span AS (SELECT body, min(starts_on) AS first, max(starts_on) AS last FROM matched GROUP BY body),
            held AS (SELECT DISTINCT a.record_key, a.details ? '{ReunionsAssemblee.List}' AS listed FROM span s JOIN core.participation b ON b.org_id = s.body AND b.role = '{ReunionsAssemblee.Body}' AND b.{Ballots.Published}
                JOIN core.activity a ON a.id = b.activity_id AND a.status = '{ReunionsAssemblee.Held}' AND a.starts_on BETWEEN s.first AND s.last),
            listed AS (SELECT * FROM matched ORDER BY starts_on DESC NULLS LAST, record_key DESC LIMIT @size OFFSET @skip)
            SELECT n.*, (SELECT count(*) FROM held) AS held, (SELECT count(*) FROM held WHERE listed) AS listed, (SELECT array_agg(DISTINCT document_id) FROM taken) AS documents,
                a.id, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.role, a.source, o.id AS bodyId, o.name AS body
            FROM (SELECT count(*) AS total, count(*) FILTER (WHERE role = '{Participation.Present}') AS present, count(*) FILTER (WHERE role = '{Participation.Excused}') AS excused, count(*) FILTER (WHERE role = '{Participation.Absent}') AS absent FROM matched) n
                LEFT JOIN listed a ON true LEFT JOIN {Database.Live}.org_member k ON k.mention_id = a.body LEFT JOIN {Database.Live}.org o ON o.id = k.org_id ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, words = wanted.Words, from = wanted.From, to = wanted.To, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        var first = rows[0];
        return new(name, first.Total, first.Present, first.Excused, first.Absent, first.Held, first.Listed,
            [.. rows.Where(r => r.Id is not null).Select(r => new PresenceShown(r.Id!.Value, r.Title, r.StartsOn is { } on ? new(r.StartsRaw, on, r.StartsPrecision!) : null, r.Role, r.BodyId is { } body ? new(body, r.Body!) : null, r.Source))],
            await Amendments.FilesAsync(db, first.Documents, token));
    }
}
