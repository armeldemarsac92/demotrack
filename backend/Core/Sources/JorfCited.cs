using System.Globalization;
using System.Text.RegularExpressions;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Une personne qu'une autre source dit nommée dans un texte officiel.
internal sealed record Cited(string Given, string Family);

// Les textes qu'une autre source cite et qui ne nomment personne à un poste, surtout les délégations de signature.
// Seule la personne citée y est cherchée. Le texte dit la qualité qu'elle avait ce jour-là.
internal static partial class JorfCited
{
    internal const string Kind = "délégation de signature";
    private const int LongestExcerpt = 600, LongestQuality = 250;
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // Une ligne par texte et par personne citée, à côté des rectificatifs.
    internal const string Asking = """
        SELECT DISTINCT t || '|' || given_names || '|' || family_name FROM core.person_mention, regexp_split_to_table(attributes->>'textes_cités', ' ') t WHERE attributes ? 'textes_cités' AND t LIKE 'JORFTEXT%'
        """;

    internal static ILookup<string, Cited> Load(IEnumerable<string> kept) => kept.Order(StringComparer.Ordinal).Select(k => k.Split('|')).ToLookup(k => k[0], k => new Cited(k[1], k[2]));

    internal static IEnumerable<Row> Read(JorfArticle article, string[] lines, IEnumerable<Cited> cited)
    {
        foreach (var person in cited)
            for (var i = 0; i < lines.Length; i++)
                if (Find(lines[i], person) is var (at, given, family, end))
                {
                    var quality = Quality().Match(lines[i][end..]) is { Success: true } said && said.Groups["quality"].Value.Trim(' ', ',') is { Length: > 2 and <= LongestQuality } text ? text : null;
                    foreach (var row in Write(article, lines, new(i, at, Before().Match(lines[i][..at]) is { Success: true } civility ? civility.Groups["civility"].Value : null, given, family, quality), quality, null))
                        yield return row;
                    break;
                }
    }

    // body : l'organisme qui délègue, quand le titre ne donne pas de service.
    // Une délégation dit aussi le poste de chaque délégataire, cité ailleurs ou non. Une personne n'est écrite qu'une fois par article.
    internal static IEnumerable<Row> ReadDelegations(JorfArticle article, string[] lines, IEnumerable<Cited> cited, string? body = null)
    {
        var seen = new HashSet<string>();
        var service = JorfDelegations.Service(article.Title) ?? body;
        foreach (var held in JorfDelegations.Read(lines))
            if (held.Post is { } post && seen.Add(Build.Names.Label($"{held.Given} {held.Family}")))
                foreach (var row in Write(article, lines, held, post, service))
                    yield return row;
        foreach (var row in Read(article, lines, cited.Where(c => !seen.Contains(Build.Names.Label($"{c.Given} {c.Family}")))))
            yield return row;
    }

    private static IEnumerable<Row> Write(JorfArticle article, string[] lines, Delegate held, string? title, string? service)
    {
        var before = Addresses.Without(lines[held.Line][..held.At]);
        var line = before + Addresses.Without(lines[held.Line][held.At..]);
        var key = $"{article.Id}:{Ids.From(Kind, Build.Names.Label($"{held.Given} {held.Family}")):N}";
        var locator = $"{article.Id}, alinéa {held.Line + 1}";
        var start = Math.Clamp(before.Length - LongestExcerpt / 3, 0, Math.Max(0, line.Length - LongestExcerpt));
        var excerpt = (start > 0 ? "… " : "") + line[start..Math.Min(line.Length, start + LongestExcerpt)] + (start + LongestExcerpt < line.Length ? " …" : "");
        var mention = new PersonMention(key, locator, excerpt, $"{held.Given} {held.Family}", held.Given, held.Family)
        {
            Civility = held.Civility, Attributes = Attributes(("qualité", held.Quality), ("texte", article.TextId), ("nor", article.Nor), ("ministère", article.Nor?[..3]))
        };
        yield return mention;
        var organization = service is null ? null : new OrgMention(key, article.Id, article.Title, service) { Attributes = Attributes(("ministère", article.Nor?[..3])) };
        if (organization is not null)
            yield return organization;
        yield return new Claim(key, locator, excerpt, title is null ? Kind : "fonction")
        {
            Person = mention, Org = organization, Title = title,
            Attributes = Attributes(("mesure", Kind), ("acte", article.Title), ("texte", article.TextId), ("signé_le", article.Signed), ("publié_le", article.Published), ("page", article.Page))
        };
    }

    // « Mme Anne-Laure ETAIX » pour « Anne-Laure Étaix » : sans casse, accents, tirets ni espaces.
    private static (int At, string Given, string Family, int End)? Find(string line, Cited person)
    {
        for (var from = 0; from < line.Length && IndexOf(line, person.Given, from) is var (at, length); from = at + 1)
        {
            var next = at + length;
            while (next < line.Length && line[next] is ' ' or '\u00a0' or '-')
                next++;
            if (next > at + length && (at == 0 || !char.IsLetter(line[at - 1])) && IndexOf(line, person.Family, next) is var (family, size) && family == next
                && (family + size == line.Length || !char.IsLetter(line[family + size])))
                return (at, line.Substring(at, length), line.Substring(family, size), family + size);
        }
        return null;
    }

    private static (int At, int Length)? IndexOf(string line, string name, int from) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(line.AsSpan(from), name, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols, out var length) is >= 0 and var at
            ? (from + at, length) : null;

    private static IReadOnlyDictionary<string, string> Attributes(params (string Name, string? Value)[] values) => values.Where(v => v.Value is not null).ToDictionary(v => v.Name, v => v.Value!);

    [GeneratedRegex(@"\A,\s*(?!\s|(?:la )?(?:présente )?délégation\b|la même\b|les? )(?<quality>.+?)(?=,?\s+(?:(?:et|ou|ainsi que)\s+)?(?:à\s+)?(?:M\.|MM\.|Mmes?\b)|,?\s+(?:à l['’]effet|reçoi(?:t|vent)|pour\b|dans la limite|directement placée?)|\s*[;.«»]|\s*\z)", Options)]
    private static partial Regex Quality();

    [GeneratedRegex(@"\b(?<civility>M\.|Mme)\s+(?:[^,;.]{0,40}\s)?\z", Options)]
    private static partial Regex Before();
}
