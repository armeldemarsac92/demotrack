using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Une paire tranchée à la main. Same est vide quand la réponse manque ou que les actes ne permettent pas de le dire.
internal sealed record GoldenPair(string First, string Second, bool Answered, bool? Same);

// La mesure manuelle : ce que le programme a décidé pour les paires de tests/golden.
internal sealed partial record Golden(int Pairs, int Answered, int Unsure, int Missing, double? Precision, double? Recall)
{
    // Un fichier de réponses tranchées à la main, quand il est là.
    internal static string? Read(IConfiguration configuration, string key, string usual) =>
        (configuration[$"Demotrack:{key}"] ?? $"tests/golden/{usual}") is var path && File.Exists(path) ? File.ReadAllText(path) : null;

    // Une réponse est une seule case cochée.
    internal static GoldenPair[] Parse(string text) => [.. text.Split("\n## Paire ").Skip(1).Select(pair =>
    {
        var keys = Keys().Match(pair);
        var ticked = Ticked().Matches(pair).Select(m => m.Groups[1].Value).ToArray();
        return new GoldenPair(keys.Groups[1].Value, keys.Groups[2].Value, ticked.Length == 1, ticked switch
        {
            ["même personne"] => true, ["deux personnes"] => false, _ => null
        });
    })];

    // Vide tant qu'aucune réponse n'est remplie.
    internal static Golden? Measure(GoldenPair[] pairs, IReadOnlyDictionary<string, Guid> cards)
    {
        var answered = pairs.Where(p => p.Answered).ToArray();
        if (answered.Length == 0)
            return null;
        var known = answered.Where(p => cards.ContainsKey(p.First) && cards.ContainsKey(p.Second)).ToArray();
        var decided = known.Where(p => p.Same is not null).Select(p => (Same: p.Same!.Value, Joined: cards[p.First] == cards[p.Second])).ToArray();
        return new(pairs.Length, answered.Length, answered.Count(p => p.Same is null), answered.Length - known.Length,
            Share(decided.Where(p => p.Joined).Select(p => p.Same)), Share(decided.Where(p => p.Same).Select(p => p.Joined)));

        static double? Share(IEnumerable<bool> values) => values.ToArray() is { Length: > 0 } all ? (double)all.Count(v => v) / all.Length : null;
    }

    internal static async Task<Golden?> TakeAsync(NpgsqlConnection db, string schema, string text, CancellationToken token)
    {
        var pairs = Parse(text);
        var cards = await db.QueryAsync<(string Key, Guid Card)>(new CommandDefinition(
            $"SELECT record_key, person_id FROM {schema}.person_member WHERE record_key = ANY(@keys) ORDER BY 1, 2",
            new { keys = pairs.SelectMany(p => new[] { p.First, p.Second }).ToArray() }, cancellationToken: token));
        return Measure(pairs, cards.DistinctBy(c => c.Key).ToDictionary(c => c.Key, c => c.Card));
    }

    [GeneratedRegex(@"^Repères : `([^`]+)` `([^`]+)`", RegexOptions.Multiline)]
    private static partial Regex Keys();

    [GeneratedRegex(@"^- \[[xX]\] (.+?)\s*$", RegexOptions.Multiline)]
    internal static partial Regex Ticked();
}
