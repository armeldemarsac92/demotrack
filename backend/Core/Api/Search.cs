using Dapper;
using Demotrack.Core.Build;
using Npgsql;

namespace Demotrack.Core.Api;

// Name : le nom de la fiche. Match : l'écriture ou la fonction qui a répondu à la recherche.
// Pour départager les homonymes : la dernière fonction d'une personne, le rattachement et le nombre de personnes d'un organisme.
internal sealed record Found(string Kind, Guid Id, string Name, string Match, string? Type, string? Parent, long? People)
{
    public EpisodeShown? Latest { get; init; }
}

// Kind : personne ou organisme. From et To : des années, bornes comprises.
internal sealed record Filter(string? Kind = null, int? From = null, int? To = null);

// Cherche une personne ou un organisme. PostgreSQL seul : accents, casse, ordre des mots et fautes de frappe ne comptent pas.
internal static class Search
{
    private const int ShortestWord = 3;
    // Un intitulé plus long est copié, pas tapé : ses mots les plus longs, donc les plus rares, suffisent à le retrouver vite.
    private const int LongestTyped = 6;
    private const int RarestWords = 4;
    // Quand tous les mots y sont, le texte le plus proche est celui dont la longueur l'est aussi. Bien plus rapide qu'une similarité.
    private const string Closeness = "least(length(@query), length(normalized))::real / greatest(length(@query), length(normalized))";

    internal static async Task<Found[]> RunAsync(NpgsqlConnection db, string text, Filter filter, int limit, CancellationToken token)
    {
        var query = Names.Label(text);
        if (query == "")
            return [];
        var parameters = new DynamicParameters(new { query, limit, kind = filter.Kind, from = Day(filter.From, 1, 1), to = Day(filter.To, 12, 31) });
        // Des lettres et des chiffres seulement : aucun caractère à échapper.
        var words = query.Split(' ').Where(w => w.Length >= ShortestWord).Distinct().ToArray();
        var copied = words.Length > LongestTyped;
        if (copied)
            words = [.. words.OrderByDescending(w => w.Length).Take(RarestWords)];
        for (var i = 0; i < words.Length; i++)
            parameters.Add($"word{i}", $"%{words[i]}%");
        var all = string.Join(" AND ", words.Select((_, i) => $"normalized LIKE @word{i}"));
        var offices = words.Length == 0 ? "" : $"""
            UNION ALL SELECT kind, entity_id, text, weight * (1 + {Closeness}) FROM {Database.Live}.search_entry
            WHERE weight < 1 AND {all} AND (@kind::text IS NULL OR kind = @kind)
            """;
        // Exercée pendant la période : commencée avant sa fin, et encore attestée après son début.
        var period = filter is { From: null, To: null } ? "" : $"WHERE kind = 'personne' AND {InOffice("person_id")} OR kind = 'organisme' AND {InOffice("org_id")}";
        var found = (await db.QueryAsync<Found>(new CommandDefinition($"""
            WITH found AS (
                SELECT kind, entity_id, text, weight * ({(copied ? "1 + " + Closeness : "word_similarity(@query, normalized) + similarity(@query, normalized)")}) AS score FROM {Database.Live}.search_entry
                WHERE weight = 1 AND (@kind::text IS NULL OR kind = @kind) AND {(copied ? all : "@query <% normalized")} {offices}),
            best AS (
                SELECT kind, entity_id, (array_agg(text ORDER BY score DESC, text))[1] AS match, max(score) AS score FROM found f {period}
                GROUP BY kind, entity_id ORDER BY score DESC FETCH FIRST @limit ROWS WITH TIES),
            -- Des homonymes ont le même score : la fiche qui a le plus de fonctions attestées passe devant.
            ranked AS (
                SELECT *, CASE kind WHEN 'personne' THEN (SELECT count(*) FROM {Database.Live}.episode WHERE person_id = entity_id)
                    ELSE (SELECT count(*) FROM {Database.Live}.episode WHERE org_id = entity_id) END AS held FROM best
                ORDER BY score DESC, held DESC, entity_id LIMIT @limit)
            SELECT b.kind, b.entity_id AS id, coalesce(p.name, o.name) AS name, b.match, o.kind AS type,
                (SELECT r.name FROM {Database.Live}.edge e JOIN {Database.Live}.org r ON r.id = e.to_id WHERE b.kind = 'organisme' AND e.from_id = o.id AND e.kind IN ('rattachement', 'ministère') ORDER BY e.kind = 'ministère', e.last_seen DESC, r.id LIMIT 1) AS parent,
                CASE WHEN b.kind = 'organisme' THEN (SELECT count(DISTINCT person_id) FROM {Database.Live}.episode WHERE org_id = o.id) END AS people
            FROM ranked b
            LEFT JOIN {Database.Live}.person p ON b.kind = 'personne' AND p.id = b.entity_id LEFT JOIN {Database.Live}.org o ON b.kind = 'organisme' AND o.id = b.entity_id
            ORDER BY b.score DESC, b.held DESC, b.entity_id
            """, parameters, cancellationToken: token))).ToArray();
        var latest = await Reads.LatestAsync(db, [.. found.Where(f => f.Kind == "personne").Select(f => f.Id)], token);
        return [.. found.Select(f => f with { Latest = latest.GetValueOrDefault(f.Id) })];
    }

    private static string InOffice(string card) => $"""
        EXISTS (SELECT FROM {Database.Live}.episode e WHERE e.{card} = entity_id AND (@to::date IS NULL OR coalesce(e.starts_on, e.first_seen) <= @to::date)
            AND (@from::date IS NULL OR greatest(e.starts_on, coalesce(e.ends_on, e.last_seen)) >= @from::date))
        """;

    private static string? Day(int? year, int month, int day) => year is >= 1 and <= 9999 ? $"{year:0000}-{month:00}-{day:00}" : null;
}
