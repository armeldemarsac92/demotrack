using System.Text.RegularExpressions;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les décrets d'attributions : quelles administrations sont placées sous l'autorité de quel ministre.
internal static partial class JorfPowers
{
    internal const string Kind = "autorité";
    private const string Body = @"(?:direction|délégation|secrétariat|inspection|service|conseil|commissariat|haut|mission|agence|office|institut|bureau|contrôle|état-major|centre|autorité|comité|école|département)\b";
    private const int LongestExcerpt = 600;
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // « ministre d'État, ministre de l'intérieur » : « Ministère de l'intérieur ». Vide si ce n'est pas une fonction du Gouvernement.
    internal static string? Portfolio(string? office)
    {
        if (office is null || !Office().IsMatch(office))
            return null;
        var name = Honours().Replace(Council().Replace(office, ""), "");
        if (name.StartsWith("Premi", StringComparison.OrdinalIgnoreCase))
            return "Premier ministre";
        name = name.Replace("déléguée", "délégué", StringComparison.Ordinal).Replace("chargée", "chargé", StringComparison.Ordinal);
        return Head().Replace(name, head => head.Value[0] is 'm' or 'M' ? "Ministère" : head.Value[0] is 's' or 'S' ? "Secrétariat d'" : "Haut-commissariat", 1);
    }

    internal static IEnumerable<Row> Read(JorfArticle article)
    {
        if (Portfolio(Title().Match(article.Title) is { Success: true } title ? title.Groups["office"].Value : null) is not { } ministry)
            yield break;
        var minister = new OrgMention($"{article.Id}:ministère", article.Id, article.Title, ministry);
        var seen = new HashSet<string>();
        for (var i = 0; i < article.Lines.Length; i++)
            foreach (var (name, line, excerpt) in Bodies(article.Lines, i))
            {
                var hash = $"{article.Id}:{Ids.From(Kind, Build.Names.Label(name)):N}";
                if (!seen.Add(hash))
                    continue;
                if (seen.Count == 1)
                    yield return minister;
                var locator = $"{article.Id}, alinéa {line + 1}";
                // « Secrétariat général » ne désigne rien sans son ministère.
                var generic = name.Count(c => c == ' ') < 2;
                var body = new OrgMention(hash, locator, excerpt, name) { Attributes = generic ? new Dictionary<string, string> { ["ministère"] = ministry } : new() };
                yield return body;
                yield return new Claim(hash, locator, excerpt, Kind)
                {
                    Org = body, OtherOrg = minister,
                    Attributes = new Dictionary<string, string> { ["acte"] = article.Title, ["texte"] = article.TextId, ["publié_le"] = article.Published, ["page"] = article.Page }
                };
            }
    }

    // « Il a autorité sur la direction A, la direction B et sur le service C. » ou la même liste, un service par ligne.
    private static IEnumerable<(string Name, int Line, string Excerpt)> Bodies(string[] lines, int at)
    {
        // Un décret qui retire des mots cite ce qu'il retire.
        if (lines[at].Contains("les mots", StringComparison.OrdinalIgnoreCase))
            yield break;
        // « a autorité : 1° Sur tous les services… ; 2° Conjointement avec…, sur la direction C ».
        if (Heading().IsMatch(lines[at]))
            for (var i = at + 1; i < lines.Length && Item().Match(lines[i]) is { Success: true } item; i++)
                if (Upon().Match(item.Groups["text"].Value) is { Success: true } upon)
                    foreach (var part in Separator().Split(upon.Groups["list"].Value))
                        if (Name(part) is { } name)
                            yield return (name, i, Cut($"{lines[at]} {lines[i]}", name));
        foreach (Match match in Authority().Matches(lines[at]))
        {
            var list = match.Groups["list"].Value.Trim();
            if (list is "" or ":")
                for (var i = at + 1; i < lines.Length && Item().Match(lines[i]) is { Success: true } item; i++)
                {
                    if (Name(item.Groups["text"].Value) is { } name)
                        yield return (name, i, Cut($"{lines[at]} {lines[i]}", name));
                }
            else
                foreach (var part in Separator().Split(list))
                    if (Name(part) is { } name)
                        yield return (name, at, Cut(lines[at], name));
        }
    }

    // Un service ou une direction, sans son article ni ce qui limite l'autorité. Une personne (« le délégué interministériel ») n'est pas un organisme.
    private static string? Name(string text)
    {
        if (Service().Match(text.Trim()) is not { Success: true } match)
            return null;
        var name = Limits().Replace(match.Groups["name"].Value, "");
        if (Quoted().Match(name) is { Success: true } quoted)
            name = quoted.Groups["name"].Value;
        name = name.Trim(' ', ',', '.', ';', ':', '«', '»', '“', '”');
        return name.Length is > 5 and < 200 && name.Contains(' ') ? char.ToUpperInvariant(name[0]) + name[1..] : null;
    }

    internal static string Cut(string text, string name)
    {
        text = Addresses.Without(text);
        if (text.Length <= LongestExcerpt)
            return text;
        var start = Math.Clamp(text.IndexOf(name, StringComparison.OrdinalIgnoreCase) - LongestExcerpt / 3, 0, text.Length - LongestExcerpt);
        return (start > 0 ? "… " : "") + text.Substring(start, LongestExcerpt).Trim() + (start + LongestExcerpt < text.Length ? " …" : "");
    }

    [GeneratedRegex(@"\brelatifs? aux attributions (?:déléguées )?(?:du |de la |de l['’]|au |à la |à l['’]|à )(?<office>\S.*)\z", Options)]
    private static partial Regex Title();

    // Un « ministre plénipotentiaire » est un diplomate, un « haut-commissaire de la République » un préfet.
    [GeneratedRegex(@"\A(?:ministre d['’][ÉE]tat, |garde des sceaux, )*(?:ministre(?: déléguée?)?,? (?:d[eu]s? |de l|d['’]|chargée?\b|auprès\b|porte-parole\b)|secrétaire d['’][ÉE]tat\b|premi(?:er|ère) ministre(?=\z|,)|haute?-commissaire (?:à|aux?) )", Options)]
    private static partial Regex Office();

    [GeneratedRegex(@"\A(?:ministre d['’][ÉE]tat, |garde des sceaux, )+", Options)]
    private static partial Regex Honours();

    [GeneratedRegex(@"(?:,? et participe|\. (?:Il|Elle) participe) au conseil\b.*\z", Options)]
    private static partial Regex Council();

    [GeneratedRegex(@"\A(?:ministre|secrétaire d['’]|haute?-commissaire)", Options)]
    private static partial Regex Head();

    [GeneratedRegex(@"\bautorité(?: conjointe)?(?:,[^.:;]*?,| conjointement[^.:;]*?)? sur\b(?<list>[^;]*?)(?=\.(?:\s|\z)|;|\z)", Options)]
    private static partial Regex Authority();

    [GeneratedRegex(@"\bautorité\s*:\z", Options)]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?:\A|\s)sur (?=l[ea] |l['’])(?<list>[^;.]*)", Options)]
    private static partial Regex Upon();

    [GeneratedRegex(@"\A\s*(?:[-–—•]|\d+°|[a-z]\))\s*(?<text>.+)", Options)]
    private static partial Regex Item();

    [GeneratedRegex(@"(?:,|\bet\b|\bainsi que\b|\s)+\bsur (?=l[ea]s? |l['’])|, (?=l[ea]s? |l['’])|,? et (?=(?:l[ea] |l['’])" + Body + ")", Options)]
    private static partial Regex Separator();

    [GeneratedRegex(@"\A(?:sur )?(?:l[ea] |l['’])(?<name>" + Body + @".*)\z", Options)]
    private static partial Regex Service();

    [GeneratedRegex(@",?(?: et,?)? conjointement\b.*\z|, (?:pour|dans|en|lorsque|tel(?:le)? que|à l['’]exception)\b.*\z| (?:pour (?:l['’]exercice|les questions|ses|son|ce qui)|dans les? (?:limites?|domaine)|en tant que|lorsque|mentionnée?|régie?|visée?|prévue?|définie?|instituée?|créée?|placée?|relevant)\b.*\z", Options)]
    private static partial Regex Limits();

    [GeneratedRegex(@"\b(?:dénommée?|intitulée?)\s*[«“]\s*(?<name>[^»”]+?)\s*[»”]", Options)]
    private static partial Regex Quoted();
}
