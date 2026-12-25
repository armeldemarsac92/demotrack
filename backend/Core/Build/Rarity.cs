using Dapper;
using Demotrack.Core.Collect;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Build;

// La fréquence d'un nom dans la population de référence, comptée en personnes distinctes (nom et naissance).
internal sealed class Rarity
{
    private readonly Dictionary<(string First, string Family), int> full = [];
    private readonly Dictionary<string, int> firsts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> families = new(StringComparer.Ordinal);

    internal Rarity(IEnumerable<Elected> population)
    {
        var known = new HashSet<(string, string, string)>();
        foreach (var elected in population)
            if (Names.Read(elected.Given, elected.Family) is { } name && known.Add((name.First, name.Families[0].Key, elected.Birth)))
            {
                Count(full, (name.First, name.Families[0].Key));
                Count(firsts, name.First);
                Count(families, name.Families[0].Key);
                People++;
            }

        static void Count<T>(Dictionary<T, int> counts, T key) where T : notnull => counts[key] = counts.GetValueOrDefault(key) + 1;
    }

    internal int People { get; }

    // Un nom absent vaut le produit de ses deux parties. Une partie absente compte pour une demi-personne :
    // elle est rare, mais on ne l'a pas vue.
    internal double Of(string first, string family) => People == 0 ? 1
        : full.TryGetValue((first, family), out var count) ? (double)count / People
        : Share(firsts, first) * Share(families, family);

    private double Share(Dictionary<string, int> counts, string key) => Math.Max(counts.GetValueOrDefault(key), 0.5) / People;

    // La dernière édition de chaque fichier du répertoire.
    internal static async Task<IReadOnlyList<Elected>> LoadAsync(NpgsqlConnection db, FileStore files, CancellationToken token)
    {
        var population = new List<Elected>();
        foreach (var sha256 in await db.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT ON (external_id) sha256 FROM core.document WHERE source = 'rne' AND reader_version IS NOT NULL
            ORDER BY external_id, published_on DESC NULLS LAST, fetched_at DESC, id
            """, cancellationToken: token)))
        {
            await using var content = files.Read("rne", sha256);
            population.AddRange(Rne.People(content));
        }
        return population;
    }
}
