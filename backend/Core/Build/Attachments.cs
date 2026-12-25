using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Un rattachement vérifié : la mention lue, et l'identifiant officiel de la fiche retenue le jour du tirage. Right est vide quand rien ne permet de le dire.
internal sealed record CheckedAttachment(string Source, string Key, string Authority, string Value, bool Answered, bool? Right);

// La part de rattachements justes, d'après les réponses de tests/golden/rattachements-organismes.md.
internal sealed partial record Attachments(int Cases, int Answered, int Unsure, int Moved, double? Share)
{
    internal const double Threshold = 0.95;

    internal static string? Read(IConfiguration configuration) =>
        (configuration["Demotrack:Attachments"] ?? "tests/golden/rattachements-organismes.md") is var path && File.Exists(path) ? File.ReadAllText(path) : null;

    internal static CheckedAttachment[] Parse(string text) => [.. text.Split("\n## Rattachement ").Skip(1).Select(part =>
    {
        var keys = Keys().Match(part).Groups;
        var ticked = Golden.Ticked().Matches(part).Select(m => m.Groups[1].Value).ToArray();
        return new CheckedAttachment(keys[1].Value, keys[2].Value, keys[3].Value, keys[4].Value, ticked.Length == 1, ticked switch { ["juste"] => true, ["faux"] => false, _ => null });
    })];

    // Vide tant qu'aucune réponse n'est remplie. Un rattachement juste que le programme ne fait plus compte comme une erreur. Un faux qu'il ne fait plus reste à revérifier.
    internal static Attachments? Measure(CheckedAttachment[] cases, Func<CheckedAttachment, bool> stands)
    {
        var answered = cases.Where(c => c.Answered).ToArray();
        if (answered.Length == 0)
            return null;
        var moved = answered.Where(c => c.Right is not null && !stands(c)).ToHashSet();
        var decided = answered.Where(c => c.Right is true || c.Right is false && !moved.Contains(c)).ToArray();
        return new(cases.Length, answered.Length, answered.Count(c => c.Right is null), moved.Count,
            decided.Length == 0 ? null : (double)decided.Count(c => c.Right is true && !moved.Contains(c)) / decided.Length);
    }

    internal static async Task<Attachments?> TakeAsync(NpgsqlConnection db, string schema, string text, CancellationToken token)
    {
        var cases = Parse(text);
        var standing = (await db.QueryAsync<(string, string, string, string)>(new CommandDefinition($"""
            SELECT DISTINCT k.source, k.record_key, i->>'authority', i->>'value' FROM {schema}.org_member k JOIN {schema}.org_member n ON n.org_id = k.org_id
                JOIN core.org_mention m ON m.id = n.mention_id CROSS JOIN jsonb_array_elements(m.identifiers) i
            WHERE k.record_key = ANY (@keys)
            """, new { keys = cases.Select(c => c.Key).ToArray() }, cancellationToken: token))).ToHashSet();
        return Measure(cases, c => standing.Contains((c.Source, c.Key, c.Authority, c.Value)));
    }

    [GeneratedRegex(@"^Repères : `([^`]+)` `([^`]+)` `([^`]+)` `([^`]+)`", RegexOptions.Multiline)]
    private static partial Regex Keys();
}
