using System.Text.RegularExpressions;

namespace Demotrack.Core.Sources;

// La situation dans laquelle une mesure place un agent : elle se lit dans la ligne citée, sans LLM. Vide pour une nomination ou une fin ordinaires.
internal static partial class JorfSituations
{
    internal const string Name = "situation";
    internal const string Leave = "disponibilité", Secondment = "détachement", Return = "réintégration", Kept = "maintien", Acting = "intérim", Retirement = "retraite";

    // L'intitulé de la mesure passe d'abord : une ligne peut dire une réintégration, puis un départ en retraite.
    internal static string? Read(string line, string family, string? title, bool end)
    {
        if (title is not null && Of(Title(), title) is { } named)
            return named;
        var from = line.IndexOf(family, StringComparison.OrdinalIgnoreCase);
        if (from < 0)
            return null;
        // Ce qui suit le nom, jusqu'à la personne suivante. « En remplacement de M. X, détaché » ne parle que de X.
        var said = line[(from + family.Length)..];
        if (Others().Match(said) is { Success: true, Index: var stop })
            said = said[..stop];
        // « M. X, en disponibilité, est réintégré » : seul compte ce que dit le verbe.
        var situation = Of(Verb(), said);
        if (situation is null && !Be().IsMatch(said))
        {
            // Le verbe est avant le nom : « Sont maintenus en disponibilité : M. X », « Est admis à la retraite M. X ».
            var before = Someone().Count(line[..from]) > 1 ? line[..(line.LastIndexOf(':', from) + 1)] : line[..from];
            // « M. X, maintenu en service détaché » : sans verbe, seulement juste après le nom. Plus loin, c'est ce que la personne était.
            situation = Of(Verb(), before) ?? (Remains().Match(said) is { Success: true } kept ? Of(Title(), kept.Value) ?? Kept : null);
        }
        return situation != Retirement || end ? situation : null;
    }

    private static string? Of(Regex form, string text)
    {
        var found = form.Match(text);
        return new[] { ("d", Leave), ("s", Secondment), ("r", Return), ("k", Kept), ("i", Acting), ("p", Retirement) }.FirstOrDefault(g => found.Groups[g.Item1].Success).Item2;
    }

    private const string Situations = """
        (?:
          (?<d>(?:position\ de\ |situation\ de\ |mis\w*\ en\ |plac\w*\ en\ |maint\w*\ en\ |\Aen\ )(?:position\ de\ )?disponibilité)
        | (?<s>(?:position\ de\ |maint\w*\ en\ |plac\w*\ en\ )(?:position\ de\ )?(?:service\ )?détach\w*|service\ détaché)
        | (?<r>réintégr\w+)
        | (?<i>par\ intérim|intérim\ d\w+|\bintérimaires?)
        | (?<p>(?:droits?\ |admis\w*\ |mis\w*\ )à\ (?:la|(?:une\ )?pension\ de)\ retraite)
        """;

    [GeneratedRegex(Situations + ")", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    [GeneratedRegex(@"\b(?:est|sont),?\ (?:(?!nommé|affecté|remplacement|chargé\ d)[^;:]){0,220}?" + Situations + @"
        | (?<s>\bdétachée?s?\b) | (?<k>\bmaintenue?s?\b(?![^.;:]{0,60}\b(?:disponibilité|détach))) | chargée?s?\ (?:de\ l['’]|d['’])(?<i>intérim) )
        | \bnommée?s?\b[^.;:]{0,200}?\ et\ (?<s>détachée?s?)\b | \bmis\ fin\b[^.;]{0,80}?\ (?<r>au\ détachement|à\ la\ disponibilité)\b", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Verb();

    [GeneratedRegex(@"\b(?:est|sont)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Be();

    [GeneratedRegex(@"\b(?:MM?\.|Mmes?|Mlles?)\s+(?:\p{Ll}[\p{L}'’]*\s+)*\p{Lu}", RegexOptions.CultureInvariant)]
    private static partial Regex Someone();

    [GeneratedRegex(@"\A(?:\s*\([^)]*\))?,\s*maintenue?\b[^.;:]{0,80}", RegexOptions.CultureInvariant)]
    private static partial Regex Remains();

    [GeneratedRegex(@"\ben remplacement d|[.;]\s+(?:MM?\.|Mmes?|Mlles?)\s|\bIl est mis fin\b", RegexOptions.CultureInvariant)]
    private static partial Regex Others();
}
