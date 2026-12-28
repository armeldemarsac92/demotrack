using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les mandats qu'une annonce légale donne à une personne déjà liée à cette société par une autre source.
// Le nom seul ne suffit jamais : la société est le second indice. Les autres dirigeants cités n'ont pas de fiche.
internal static partial class MandatsBodacc
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private const string Office = "président|présidente|vice-présidente?|directeur général|directrice générale|directeur général délégué|directrice générale déléguée|administrateur|administratrice|gérante?|co-?gérante?|censeur|membre du (?:directoire|conseil)";

    // Chaque ligne : « siren|prénom|nom ». Une fiche qui dit déjà ce mandat n'est pas concernée, et une annonce ne se justifie pas elle-même.
    internal const string Linked = $"""
        SELECT DISTINCT o.siren || '|' || p.given_names || '|' || n.family
        FROM {Database.Live}.episode e JOIN {Database.Live}.org o ON o.id = e.org_id JOIN {Database.Live}.person p ON p.id = e.person_id
        CROSS JOIN LATERAL (VALUES (p.family_name), (p.usage_name)) n(family)
        WHERE o.siren IS NOT NULL AND p.given_names <> '' AND n.family <> '' AND EXISTS (SELECT FROM {Database.Live}.episode_evidence v WHERE v.episode_id = e.id AND v.source <> 'bodacc')
            AND NOT EXISTS (SELECT FROM {Database.Live}.episode m WHERE m.person_id = e.person_id AND m.org_id = e.org_id
                AND EXISTS (SELECT FROM {Database.Live}.episode_evidence v WHERE v.episode_id = m.id AND v.source <> 'bodacc')
                AND (m.kind IN ('direction', 'activité professionnelle') OR m.title ~* '{Office}|conseil|suppléant|titulaire|pdg|gouverneur|surveillance|membre'))
        """;

    internal static ILookup<string, (string Given, string Family)> Load(IReadOnlySet<string> kept) =>
        kept.Select(k => k.Split('|')).Where(k => k.Length == 3).OrderBy(k => k[1], StringComparer.Ordinal).ThenBy(k => k[2], StringComparer.Ordinal)
            .ToLookup(k => k[0], k => (k[1].Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)[0], k[2]));

    internal static IEnumerable<Row> Write(string id, string place, string siren, string company, string board, IReadOnlyDictionary<string, string> attributes, IEnumerable<(string Given, string Family)> people)
    {
        foreach (var (title, leaving, name) in Read(board))
        {
            var written = $"{Plain(name)} ";
            if (people.FirstOrDefault(p => written.StartsWith($"{Plain(p.Family)} {Plain(p.Given)} ", StringComparison.Ordinal)) is not { Family: { } family })
                continue;
            var key = $"{id}:{siren}:{Ids.From(title, name):N}";
            var given = string.Join(' ', Words().Matches(name).Skip(Words().Matches(family).Count).Select(m => m.Value));
            var excerpt = $"{title}{(leaving ? " partant" : "")} : {name}";
            var person = new PersonMention(key, place, excerpt, name, given, family);
            var org = new OrgMention(key, place, excerpt, company) { Identifiers = [new("siren", siren)] };
            yield return person;
            yield return org;
            yield return new Claim(key, place, excerpt, "direction")
            {
                Person = person, Org = org, Title = title,
                Attributes = leaving ? new Dictionary<string, string>(attributes) { ["mesure"] = "fin de fonctions" } : attributes
            };
        }
    }

    // « Administrateur partant : FICTIF Paul Jean ; nomination du Président : ESSAI, Anne ». Une personne qui représente une société n'a pas elle-même le mandat.
    internal static IEnumerable<(string Title, bool Leaving, string Name)> Read(string board)
    {
        var offices = Offices().Matches(board);
        for (var i = 0; i < offices.Count; i++)
        {
            var (start, end) = (offices[i].Index + offices[i].Length, i + 1 < offices.Count ? offices[i + 1].Index : board.Length);
            var name = After().Split(board[start..end])[0].Replace(",", " ").Trim(' ', '.', ';');
            if (Mandate().IsMatch(offices[i].Groups["title"].Value) && name.Length is > 3 and < 120 && !name.Any(char.IsDigit))
                yield return (Capital(offices[i].Groups["title"].Value.Trim()), offices[i].Groups["leaving"].Success, Spaces().Replace(name, " "));
        }
    }

    private static string Capital(string title) => char.ToUpperInvariant(title[0]) + title[1..];

    private static string Plain(string text) => Names.Label(Hyphen().Replace(text, ""));

    // Tout intitulé suivi de deux-points : ceux qui ne sont pas un mandat ferment le nom qui précède.
    [GeneratedRegex(@"(?:(?:nomination|modification)\s+(?:de\s+l['’]\s*|de\s+la\s+|du\s+|de\s+))?(?<title>\b(?:administrat|président|vice-président|direct|membre|commissaire|gérant|co-?gérant|représentant|censeur|secrétaire|contrôleur|liquidateur|associé)[\p{L}'’-]*(?:\s+[\p{L}'’-]+){0,12}?)(?<leaving>\s+partante?)?\s*:\s*", Options)]
    private static partial Regex Offices();

    [GeneratedRegex($@"\A(?:{Office})\b", Options)]
    private static partial Regex Mandate();

    [GeneratedRegex(@";|\s*,?\s*\b(?:nom d['’]usage|en fonction|modification|nomination|représentée?|né|née|devient|n['’]est)\b|\s+-\s", Options)]
    private static partial Regex After();

    [GeneratedRegex(@"[\p{L}'’-]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?<=\p{L})-(?=\p{L})")]
    private static partial Regex Hyphen();
}
