using Dapper;
using Demotrack.Core.Build;
using Npgsql;

namespace Demotrack.Core.Api;

// Name : le nom de la fiche. Match : l'écriture ou la fonction qui a répondu à la recherche.
internal sealed record Found(string Kind, Guid Id, string Name, string Match);

// Cherche une personne ou un organisme. PostgreSQL seul : accents, casse, ordre des mots et fautes de frappe ne comptent pas.
internal static class Search
{
    private const int ShortestWord = 3;
    // Un intitulé plus long est copié, pas tapé : ses mots les plus longs, donc les plus rares, suffisent à le retrouver vite.
    private const int LongestTyped = 6;
    private const int RarestWords = 4;
    // Quand tous les mots y sont, le texte le plus proche est celui dont la longueur l'est aussi. Bien plus rapide qu'une similarité.
    private const string Closeness = "least(length(@query), length(normalized))::real / greatest(length(@query), length(normalized))";

    internal static async Task<Found[]> RunAsync(NpgsqlConnection db, string text, int limit, CancellationToken token)
    {
        var query = Names.Label(text);
        if (query == "")
            return [];
        var parameters = new DynamicParameters(new { query, limit });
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
            WHERE weight < 1 AND {all}
            """;
        return [.. await db.QueryAsync<Found>(new CommandDefinition($"""
            WITH found AS (
                SELECT kind, entity_id, text, weight * ({(copied ? "1 + " + Closeness : "word_similarity(@query, normalized) + similarity(@query, normalized)")}) AS score FROM {Database.Live}.search_entry
                WHERE weight = 1 AND {(copied ? all : "@query <% normalized")} {offices}),
            best AS (
                SELECT kind, entity_id, (array_agg(text ORDER BY score DESC, text))[1] AS match, max(score) AS score FROM found
                GROUP BY kind, entity_id ORDER BY score DESC, entity_id LIMIT @limit)
            SELECT b.kind, b.entity_id AS id, coalesce(p.name, o.name) AS name, b.match FROM best b
            LEFT JOIN {Database.Live}.person p ON b.kind = 'personne' AND p.id = b.entity_id LEFT JOIN {Database.Live}.org o ON b.kind = 'organisme' AND o.id = b.entity_id
            ORDER BY b.score DESC, b.entity_id
            """, parameters, cancellationToken: token))];
    }
}
