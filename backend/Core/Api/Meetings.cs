using Dapper;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Office : la fonction écrite dans la pièce, à cette date.
internal sealed record HostShown(Guid Id, string Name, string? Office);
// Others : les organismes reçus en même temps, sans fiche ici.
// Before : ce que la même ligne disait dans une édition précédente. Left : la première édition où elle ne figure plus.
internal sealed record MeetingShown(Guid Id, string Subject, DateShown? Date, string Service, string? Place, Reference[] Guests, string[] Others, HostShown[] Hosts, Doubt[] Doubts, string? Hour, WrittenBefore[] Before, DateOnly? Left, string Kind, DateShown? Until);
internal sealed record WrittenBefore(Guid Id, string Subject, DateOnly Seen);
internal sealed record MeetingsShown(string Name, long Total, MeetingShown[] Items, FileRead[] Files);

// Qui a rencontré qui, et sur quel sujet : les rencontres publiées où figure une personne ou un organisme, de la plus récente à la plus ancienne.
internal static class Meetings
{
    private sealed record Row(Guid Id, string Subject, string? Raw, DateOnly? On, string? Precision, string Service, string? Place, string? Others, Guid Document, string? Hour, DateOnly? Left, string Kind, string? EndRaw, DateOnly? EndOn, string? EndPrecision, long Total);

    // La nature des faits lus. Body : le rôle de l'organe qui a tenu la réunion, quand l'activité ne nomme pas son service.
    internal sealed record Nature(string[] Kinds, string[] Roles, string? Body = null);
    internal static readonly Nature Commission = new([RencontresCommission.Kind], [RencontresCommission.Host, RencontresCommission.Received]);
    internal static readonly Nature Hearings = new([AuditionsAssemblee.Kind], [AuditionsAssemblee.Witness, AuditionsAssemblee.Represented], ReunionsAssemblee.Body);
    internal static readonly Nature Diaries = new([Agendas.Kind], [Agendas.Host, Agendas.Guest, AuditionsAssemblee.Represented]);
    // Tout ce qui précède, et les actions de lobbying déclarées, côte à côte.
    internal static readonly Nature All = new([.. Commission.Kinds, .. Hearings.Kinds, .. Diaries.Kinds, Lobbying.Kind], [.. Commission.Roles, .. Hearings.Roles, .. Diaries.Roles, Lobbying.Declarant, Lobbying.Client], Hearings.Body);
    // Une source qui corrige ses lignes : seule la dernière écriture est comptée, les précédentes la suivent.
    private const string Corrected = $"a.details->>'{Activity.Versions}' IS NOT NULL";

    // table : person ou org.
    internal static async Task<MeetingsShown?> ReadAsync(NpgsqlConnection db, Guid asked, string table, Nature nature, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, table, asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT a.id, a.title AS subject, a.starts_raw AS raw, a.starts_on AS "on", a.starts_precision AS precision,
                coalesce(a.details->>'{RencontresCommission.Service}', (SELECT min(o.name) FROM core.participation b JOIN {Database.Live}.org_member k ON k.mention_id = b.org_id
                    JOIN {Database.Live}.org o ON o.id = k.org_id WHERE b.activity_id = a.parent_id AND b.role = @Body), '') AS service, a.details->>'{RencontresCommission.Place}' AS place, a.details->>'{RencontresCommission.Others}' AS others,
                a.document_id AS document, a.details->>'{Agendas.Hour}' AS hour,
                CASE WHEN {Corrected} THEN (SELECT min((n.fetched_at AT TIME ZONE 'UTC')::date) FROM core.document d JOIN core.document n ON n.source = d.source AND n.external_id = d.external_id AND n.reader_version IS NOT NULL
                    WHERE d.id = a.document_id AND (n.fetched_at AT TIME ZONE 'UTC')::date > a.last_seen) END AS "left", a.kind, a.ends_raw AS endRaw, a.ends_on AS endOn, a.ends_precision AS endPrecision, count(*) OVER () AS total
            FROM core.activity a
            WHERE a.kind = ANY (@Kinds) AND a.id IN (
                SELECT activity_id FROM core.participation
                WHERE {table}_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.{table}_member WHERE {table}_id = @id))
                    AND role = ANY (@Roles) AND {Ballots.Published})
                AND NOT ({Corrected} AND EXISTS (SELECT FROM (SELECT * FROM core.activity WHERE {Ballots.Published}) n WHERE n.source = a.source AND n.record_key = a.record_key AND (n.last_seen, n.since_build, a.id) > (a.last_seen, a.since_build, n.id)))
            ORDER BY a.starts_on DESC, a.record_key
            LIMIT @size OFFSET @skip
            """, new { id, size, skip = (long)(page - 1) * size, nature.Kinds, nature.Roles, nature.Body }, cancellationToken: token))).ToArray();
        var activities = rows.Select(r => r.Id).ToArray();
        var guests = (await db.QueryAsync<(Guid Activity, Guid Id, string Name)>(new CommandDefinition($"""
            SELECT DISTINCT t.activity_id, o.id, o.name
            FROM core.participation t
            JOIN {Database.Live}.org_member k ON k.mention_id = t.org_id
            JOIN {Database.Live}.org o ON o.id = k.org_id
            WHERE t.activity_id = ANY (@activities) AND t.{Ballots.Published}
            ORDER BY o.name, o.id
            """, new { activities }, cancellationToken: token))).ToLookup(g => g.Activity, g => new Reference(g.Id, g.Name));
        var hosts = (await db.QueryAsync<(Guid Activity, Guid Id, string Name, string? Office)>(new CommandDefinition($"""
            SELECT DISTINCT t.activity_id, p.id, p.name, t.value
            FROM core.participation t
            JOIN {Database.Live}.person_member k ON k.mention_id = t.person_id
            JOIN {Database.Live}.person p ON p.id = k.person_id
            WHERE t.activity_id = ANY (@activities) AND t.{Ballots.Published}
            ORDER BY p.name, p.id
            """, new { activities }, cancellationToken: token))).ToLookup(h => h.Activity, h => new HostShown(h.Id, h.Name, h.Office));
        var before = (await db.QueryAsync<(Guid Activity, Guid Id, string Subject, DateOnly Seen)>(new CommandDefinition($"""
            SELECT a.id, o.id, o.title, o.last_seen FROM core.activity a JOIN (SELECT * FROM core.activity WHERE {Ballots.Published}) o ON o.source = a.source AND o.record_key = a.record_key AND o.id <> a.id
            WHERE {Corrected} AND a.id = ANY (@activities) ORDER BY o.last_seen DESC, o.id
            """, new { activities }, cancellationToken: token))).ToLookup(b => b.Activity, b => new WrittenBefore(b.Id, b.Subject, b.Seen));
        var doubts = await Doubts.ReadAsync(db, activities, guests.SelectMany(g => g).Select(g => g.Id).Concat(hosts.SelectMany(h => h).Select(h => h.Id)), token);
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.{table} WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows.FirstOrDefault()?.Total ?? 0,
            [.. rows.Select(r => new MeetingShown(r.Id, r.Subject, r.On is { } day ? new(r.Raw, day, r.Precision!) : null, r.Service, r.Place, [.. guests[r.Id]], r.Others?.Split(Lobbying.Separator) ?? [], [.. hosts[r.Id]], [.. doubts[r.Id]], r.Hour, [.. before[r.Id]], r.Left, r.Kind, r.EndOn is { } end ? new(r.EndRaw, end, r.EndPrecision!) : null))],
            await Amendments.FilesAsync(db, rows.Select(r => r.Document).Distinct().ToArray(), token));
    }
}
