using Dapper;
using Demotrack.Core.Collect;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Build;

// La fréquence d'un nom dans la population de référence, comptée en personnes distinctes (nom et naissance).
// Un petit nombre exagère : celui qui porte seul son nom au répertoire est souvent la personne que l'on cherche, pas un homonyme.
// La méthode de Good-Turing dit ce qu'il vaut, d'après le nombre de noms vus une fois de plus.
internal sealed class Rarity
{
    // Au-delà, le nombre compté est fiable. C'est la borne usuelle de la méthode.
    private const int Small = 5;

    private readonly Dictionary<(string First, string Family), int> full = [];
    // Combien de noms sont portés par une personne, par deux personnes…
    private readonly Dictionary<int, int> shared;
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
        shared = full.Values.CountBy(n => n).ToDictionary();

        static void Count<T>(Dictionary<T, int> counts, T key) where T : notnull => counts[key] = counts.GetValueOrDefault(key) + 1;
    }

    internal int People { get; }

    // Un nom absent vaut le produit de ses deux parties, et un nom connu au moins autant. Une partie absente compte pour une demi-personne :
    // elle est rare, mais on ne l'a pas vue.
    internal double Of(string first, string family)
    {
        if (People == 0)
            return 1;
        var product = Share(firsts, first) * Share(families, family);
        return full.TryGetValue((first, family), out var count) ? Math.Max(Corrected(count) / People, product) : product;
    }

    private double Corrected(int count) =>
        count <= Small && shared.TryGetValue(count + 1, out var next) ? Math.Min(count, (count + 1.0) * next / shared[count]) : count;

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
