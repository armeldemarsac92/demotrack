using System.Text.Json;
using Dapper;
using Demotrack.Core.Build;
using Npgsql;

namespace Demotrack.Core.Api;

// Way : le sens. Office : le type de fonction publique. Sought : des mots des deux fonctions ou des deux organismes, et l'année où la seconde commence, ou celle du cabinet.
// Organization : l'organisme privé, ou celui du représentant d'intérêts.
internal sealed record PassageFilter(string? Way, string? Office, string? Level, Wanted Sought, Guid? Organization = null);
// Months : le délai entre les deux, au plus quand la fin de la première n'est pas écrite. Vide quand l'ordre est inconnu.
internal sealed record PassageShown(EpisodeShown Before, EpisodeShown After, int? Months, string Level, string[] Doubts);
internal sealed record PassagesShown(long Total, long Established, long Probable, PassageShown[] Items, FlowsShown Flows);
// Chaque nombre est celui de la liste, une fois filtrée par ce type de fonction, par cet organisme, ou par les deux.
internal sealed record FlowShown(string Office, Guid Organization, long Total);
internal sealed record FlowEnd(string Key, string Name, long Total);
// Organizations : les plus fréquents seulement.
internal sealed record FlowsShown(FlowEnd[] Offices, FlowEnd[] Organizations, FlowShown[] Links);

// Les personnes passées du public au privé ou du privé au public, et celles qui ont exercé dans un cabinet ou auprès d'un parlementaire, et comme représentant d'intérêts.
internal static class Passages
{
    private const string Level = "(@doubtful::boolean IS NULL OR (doubts <> '') = @doubtful)";
    private const int MostOrganizations = 12;

    private static readonly string Pairs = $"""
        SELECT p.*, concat_ws(' ', a.title, c.name, b.title, d.name) AS text
        FROM {Database.Live}.passage p JOIN {Database.Live}.episode a ON a.id = p.before_id JOIN {Database.Live}.episode b ON b.id = p.after_id
            LEFT JOIN {Database.Live}.org c ON c.id = a.org_id LEFT JOIN {Database.Live}.org d ON d.id = b.org_id
        WHERE p.way = @way AND (@office::text IS NULL OR p.office = @office) AND (@org::uuid IS NULL OR p.org_id = @org)
        """;

    // La dernière fonction quittée, parmi celles que les filtres gardent. Per : une par type de fonction, par organisme, ou les deux.
    // Une personne qui en a quitté deux types compte pour chacun.
    private static string Last(string per = "") => $"""
        SELECT * FROM (SELECT DISTINCT ON (after_id{per}) * FROM pairs ORDER BY after_id{per}, left_on DESC, before_id) f WHERE {Wanted.Matches("text", "since")}
        """;

    private static readonly string Counted = $"""
        SELECT office, NULL::uuid AS org, count(*) AS total FROM ({Last(", office")}) o WHERE {Level} GROUP BY office
        UNION ALL SELECT NULL, org_id, count(*) FROM ({Last(", org_id")}) o WHERE org_id IS NOT NULL AND {Level} GROUP BY org_id
        UNION ALL SELECT office, org_id, count(*) FROM ({Last(", office, org_id")}) o WHERE org_id IS NOT NULL AND {Level} GROUP BY office, org_id
        """;

    internal static async Task<PassagesShown?> ReadAsync(NpgsqlConnection db, PassageFilter filter, int page, int size, CancellationToken token)
    {
        var rows = (await db.QueryAsync<(long Established, long Probable, Guid? Before, Guid? After, int? Months, string Doubts, string? Counts)>(new CommandDefinition($"""
            WITH pairs AS MATERIALIZED ({Pairs}), found AS MATERIALIZED ({Last()}),
            listed AS (SELECT * FROM found WHERE {Level} ORDER BY since DESC, months, after_id LIMIT @size OFFSET @skip)
            SELECT (SELECT count(*) FROM found WHERE doubts = ''), (SELECT count(*) FROM found WHERE doubts <> ''), l.before_id, l.after_id, l.months, coalesce(l.doubts, ''),
                (SELECT json_agg(c) FROM ({Counted}) c)::text
            FROM (SELECT 1) one LEFT JOIN listed l ON true ORDER BY l.since DESC, l.months, l.after_id
            """, new
        {
            way = filter.Way is Moves.ToPublic or Moves.Lobbying ? filter.Way : Moves.ToPrivate,
            office = filter.Office, org = filter.Organization, doubtful = filter.Level switch { "établi" => false, "probable" => true, _ => (bool?)null },
            words = filter.Sought.Words, from = filter.Sought.From, to = filter.Sought.To, size, skip = (long)(page - 1) * size
        }, cancellationToken: token))).ToArray();
        var episodes = (await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@ids)", new { ids = rows.SelectMany(r => new[] { r.Before, r.After }).OfType<Guid>().Distinct().ToArray() }, token)).ToDictionary(e => e.Id);
        var (established, probable) = (rows[0].Established, rows[0].Probable);
        return new(filter.Level switch { "établi" => established, "probable" => probable, _ => established + probable }, established, probable,
            [.. rows.Where(r => r.After is not null).Select(r => new PassageShown(episodes[r.Before!.Value], episodes[r.After!.Value], r.Months, r.Doubts == "" ? "établi" : "probable", r.Doubts.Split('|', StringSplitOptions.RemoveEmptyEntries)))],
            await FlowsAsync(db, rows[0].Counts, token));
    }

    private sealed record Count(string? Office, Guid? Org, long Total);

    private static async Task<FlowsShown> FlowsAsync(NpgsqlConnection db, string? counts, CancellationToken token)
    {
        var all = counts is null ? [] : JsonSerializer.Deserialize<Count[]>(counts, JsonSerializerOptions.Web)!;
        var most = all.Where(c => c.Office is null).OrderByDescending(c => c.Total).ThenBy(c => c.Org).Take(MostOrganizations).ToArray();
        var names = (await Paths.CardsAsync(db, [.. most.Select(c => c.Org!.Value)], token)).ToDictionary(n => n.Id, n => n.Name);
        return new([.. all.Where(c => c.Org is null).OrderByDescending(c => c.Total).ThenBy(c => c.Office, StringComparer.Ordinal).Select(c => new FlowEnd(c.Office!, c.Office!, c.Total))],
            [.. most.Select(c => new FlowEnd($"{c.Org}", names[c.Org!.Value], c.Total))],
            [.. all.Where(c => c.Office is not null && c.Org is { } org && names.ContainsKey(org)).OrderByDescending(c => c.Total).Select(c => new FlowShown(c.Office!, c.Org!.Value, c.Total))]);
    }
}
