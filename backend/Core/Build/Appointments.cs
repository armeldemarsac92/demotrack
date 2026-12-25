using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Une nomination ou une fin de fonctions relevée à la main dans un numéro du Journal officiel.
internal sealed record Appointment(string Issue, string Article, string Person, bool End, string Job);

// Le rappel : la part des nominations relevées dans tests/golden que la lecture a retrouvées.
internal sealed record Appointments(int Expected, int Found, IReadOnlyDictionary<string, double> ByIssue)
{
    internal double Recall => (double)Found / Expected;

    // Chaque numéro compte autant : une seule longue liste ne décide pas du résultat.
    internal double Mean => ByIssue.Values.Average();

    internal static string? Read(IConfiguration configuration) =>
        (configuration["Demotrack:Appointments"] ?? "tests/golden/nominations.csv") is var path && File.Exists(path) ? File.ReadAllText(path) : null;

    // Une ligne : numéro;article;personne;mesure;fonction;lien. La première porte les titres.
    internal static Appointment[] Parse(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
        .Select(line => line.TrimEnd('\r').Split(';')).Select(c => new Appointment(c[0], c[1], c[2], c[3] == "fin", c[4]))];

    // Retrouvée : même article, même mesure, même nom. Une lecture ne compte que pour une ligne.
    internal static Appointments Measure(Appointment[] expected, IEnumerable<(string Article, string Person, bool End)> read)
    {
        var left = read.Select(r => (r.Article, r.End, Words: Words(r.Person))).ToLookup(r => (r.Article, r.End), r => r.Words)
            .ToDictionary(g => g.Key, g => g.ToList());
        var found = expected.Select(e => (e.Issue, Found: left.TryGetValue((e.Article, e.End), out var names) && Take(names, Words(e.Person)))).ToArray();
        return new(expected.Length, found.Count(f => f.Found), found.GroupBy(f => f.Issue).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Math.Round((double)g.Count(f => f.Found) / g.Count(), 3)));

        // « Hepp (André, Paul) » et « André Hepp » : le plus court des deux est contenu dans l'autre.
        static bool Take(List<HashSet<string>> names, HashSet<string> person)
        {
            var at = names.FindIndex(n => n.SetEquals(person));
            if (at < 0)
                at = names.FindIndex(n => Math.Min(n.Count, person.Count) >= 2 && (n.IsSubsetOf(person) || person.IsSubsetOf(n)));
            if (at >= 0)
                names.RemoveAt(at);
            return at >= 0;
        }
    }

    internal static async Task<Appointments> TakeAsync(NpgsqlConnection db, string text, CancellationToken token)
    {
        var expected = Parse(text);
        var read = await db.QueryAsync<(string, string, bool)>(new CommandDefinition("""
            SELECT split_part(c.record_key, ':', 1), p.raw_name, c.attributes->>'mesure' = 'fin de fonctions'
            FROM core.claim c JOIN core.person_mention p ON p.id = c.person_id
            WHERE split_part(c.record_key, ':', 1) = ANY(@articles) AND c.attributes ? 'mesure'
            """, new { articles = expected.Select(e => e.Article).Distinct().ToArray() }, commandTimeout: 0, cancellationToken: token));
        return Measure(expected, read);
    }

    private static HashSet<string> Words(string name) => [.. Names.Label(name).Split(' ')];
}
