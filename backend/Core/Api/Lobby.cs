using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Targets : des catégories de responsables, jamais des personnes. Own : l'action est menée pour le déclarant lui-même.
internal sealed record LobbyShown(string Key, string Subject, DateShown? From, DateShown? To, Reference[] Declarants, Reference[] Clients, bool Own, string[] Targets, string[] Decisions, string[] Actions, string Url);
// Declared et Served : les actions déclarées par l'organisme, et celles menées pour lui par un autre. Items : une page de la liste demandée.
internal sealed record LobbiesShown(string Name, long Declared, long Served, LobbyShown[] Items, FileRead[] Files);

// Les actions de lobbying où un organisme est déclarant ou client.
internal static class Lobby
{
    private sealed record Row(long Declared, long Served, Array? Documents, Guid? Id, string? Key, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision,
        bool Own, string? Targets, string? Decisions, string? Actions, string Url);

    internal static async Task<LobbiesShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool served, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED (SELECT DISTINCT ON (t.record_key) t.activity_id, t.role, t.document_id FROM core.participation t
                WHERE t.org_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.org_member WHERE org_id = @id)) AND t.role IN ('{Lobbying.Declarant}', '{Lobbying.Client}') AND t.{Ballots.Published}
                ORDER BY t.record_key, t.last_seen DESC, t.id),
            listed AS (SELECT DISTINCT a.* FROM taken s JOIN core.activity a ON a.id = s.activity_id WHERE s.role = @role AND a.kind = '{Lobbying.Kind}' ORDER BY a.ends_on DESC NULLS LAST, a.record_key LIMIT @size OFFSET @skip)
            SELECT n.declared, n.served, n.documents, a.id, a.record_key AS key, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.ends_raw AS endsRaw, a.ends_on AS endsOn, a.ends_precision AS endsPrecision,
                coalesce(a.details ? 'en_propre', false) AS own, a.details->>'catégories_visées' AS targets, a.details->>'décisions' AS decisions, a.details->>'actions' AS actions, a.details->>'page' AS url
            FROM (SELECT count(DISTINCT activity_id) FILTER (WHERE role = '{Lobbying.Declarant}') AS declared, count(DISTINCT activity_id) FILTER (WHERE role = '{Lobbying.Client}') AS served, array_agg(DISTINCT document_id) AS documents FROM taken) n
            LEFT JOIN listed a ON true ORDER BY a.ends_on DESC NULLS LAST, a.record_key
            """, new { id, role = served ? Lobbying.Client : Lobbying.Declarant, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var shown = rows.Where(r => r.Id is not null).ToArray();
        var parties = (await db.QueryAsync<(Guid Activity, string Role, Guid Id, string Name)>(new CommandDefinition($"""
            SELECT DISTINCT t.activity_id, t.role, o.id, o.name FROM core.participation t JOIN {Database.Live}.org_member k ON k.mention_id = t.org_id JOIN {Database.Live}.org o ON o.id = k.org_id
            WHERE t.activity_id = ANY (@activities) ORDER BY o.name, o.id
            """, new { activities = shown.Select(r => r.Id!.Value).ToArray() }, cancellationToken: token))).ToLookup(p => (p.Activity, p.Role), p => new Reference(p.Id, p.Name));
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.org WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Declared, rows[0].Served,
            [.. shown.Select(r => new LobbyShown(r.Key!, r.Title, Date(r.StartsRaw, r.StartsOn, r.StartsPrecision), Date(r.EndsRaw, r.EndsOn, r.EndsPrecision),
                [.. parties[(r.Id!.Value, Lobbying.Declarant)]], [.. parties[(r.Id!.Value, Lobbying.Client)]], r.Own, List(r.Targets), List(r.Decisions), List(r.Actions), r.Url))],
            await Amendments.FilesAsync(db, rows[0].Documents, token));

        static string[] List(string? values) => values?.Split(Lobbying.Separator) ?? [];
        static DateShown? Date(string? raw, DateOnly? on, string? precision) => on is { } day ? new(raw, day, precision!) : null;
    }
}
