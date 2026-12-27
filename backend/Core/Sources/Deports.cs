using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le registre de prévention des conflits d'intérêts : les décrets qui écartent un ministre d'un sujet.
// Le Journal officiel donne l'article de chaque décret, retrouvé par son numéro.
internal sealed partial class Deports : Source
{
    internal const string Kind = "décret de déport", Minister = "ministre écarté", Repealed = "abrogé", Repeal = "abrogation de déport";
    // L'article du Journal officiel, lu par sa propre source : il sert de repère et ne s'affiche pas seul.
    internal const string Article = "article de déport";
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    internal override string Name => "deports";
    internal override string License => "Licence ouverte · Registre de prévention des conflits d'intérêts, Premier ministre";
    internal override TimeSpan Every => TimeSpan.FromDays(1);
    internal override int ReaderVersion => 2;
    internal override string Keeping => $"SELECT DISTINCT (details->>'numéro') || '|' || (details->>'page') FROM core.activity WHERE kind = '{Article}'";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var dataset = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/registre-de-prevention-des-conflits-d-interets/", token));
        var latest = Items(dataset.RootElement, "resources").Select(r => (Url: Text(r.Item, "url"), Format: Text(r.Item, "format"), On: Text(r.Item, "last_modified")))
            .Where(r => r is { Format: "xml", Url: not null, On.Length: >= 10 }).MaxBy(r => r.On, StringComparer.Ordinal);
        return latest.Url is null ? throw new InvalidDataException("Le registre des déports ne propose plus de fichier XML.")
            : [new("registre", latest.Url, DateOnly.ParseExact(latest.On![..10], "yyyy-MM-dd"))];
    }

    // Le numéro d'un décret de déport, d'après son titre. Vide pour un autre décret.
    internal static string? Number(string title) => Recusal().IsMatch(title) && Numbered().Match(title) is { Success: true } number ? number.Groups["number"].Value : null;

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var articles = edition.Kept.Select(k => k.Split('|')).GroupBy(k => k[0]).ToDictionary(g => g.Key, g => g.Select(k => k[1]).Min(StringComparer.Ordinal)!);
        var decrees = XElement.Load(content).Descendants("Ministre").SelectMany(minister => minister.Elements().Where(e => e.Name.LocalName.StartsWith("Decret_conflit", StringComparison.Ordinal) && e.HasElements)
            .Select(e => (Person: Value(minister, "Signataire"), Office: Value(minister, "Fonction"), Title: Value(e, "Titre_decret"), Url: Value(e, "Url_decret"), Text: Value(e, "Contenu_Decret")))).ToArray();
        // « Le décret n° 2017-1088 du 29 mai 2017 est abrogé » : la seule fin attestée d'un déport.
        var ends = decrees.Where(d => d.Title is not null && d.Text is not null && Repeals().IsMatch(d.Text)).SelectMany(d => Cited().Matches(d.Text!).Select(m => (Number: m.Groups["number"].Value, By: d)))
            .Where(e => Number(e.By.Title!) != e.Number).GroupBy(e => e.Number).ToDictionary(g => g.Key, g => g.First().By.Title!);
        var (written, repeals) = (new Dictionary<string, Activity>(), new HashSet<string>());
        for (var i = 0; i < decrees.Length; i++)
        {
            var (person, office, title, url, text) = decrees[i];
            var locator = $"décret {i + 1}";
            if (person is null || office is null || title is null || text is null || Number(title) is not { } number || Signed().Match(title) is not { Success: true } signed)
            {
                yield return new Rejection(locator, locator, "décret sans ministre, sans titre ou sans texte");
                continue;
            }
            // Un décret qui en abroge un autre ne retire aucun sujet au ministre : il date la fin du premier.
            // Il reste une pièce : celle de cette fin.
            var date = JorfRows.Day(signed.Groups["date"].Value);
            if (Repeals().IsMatch(text) && !Away().IsMatch(text))
            {
                if (repeals.Add(number))
                    yield return new Activity(number, locator, text, Repeal, title) { Starts = date, Details = Attributes(("page", articles.GetValueOrDefault(number) ?? url)) };
                continue;
            }
            var end = ends.GetValueOrDefault(number);
            if (!written.TryGetValue(number, out var decree))
            {
                decree = new Activity(number, locator, text, Kind, title)
                {
                    Starts = date, Ends = end is null ? null : JorfRows.Day(Signed().Match(end).Groups["date"].Value), Status = end is null ? null : Repealed,
                    Details = Attributes(("numéro", number), ("page", articles.GetValueOrDefault(number) ?? url), ("texte", text), ("fin", end), ("abrogé_par", end is null ? null : Number(end)),
                        ("sans_article", articles.ContainsKey(number) ? null : "aucun article de ce numéro dans les fichiers ouverts du Journal officiel"))
                };
                written.Add(number, decree);
                yield return decree;
            }
            // Le registre écrit « Le ministre des sports » ou « ministre des sports ».
            var held = Leading().Replace(office, "");
            var (given, family) = Jorf.Split(person);
            var key = $"{number}:{Ids.From(Names.Label(person)):N}";
            var excerpt = $"{person}, {held}. {title}";
            var mention = new PersonMention(key, locator, excerpt, $"{given} {family}", given, family) { Attributes = Attributes(("qualité", held)) };
            yield return mention;
            yield return new Participation(key, locator, excerpt, decree, Minister) { Person = mention, Value = held };
            var ministry = JorfPowers.Portfolio(held) is { } name ? new OrgMention(key, locator, excerpt, name) { Attributes = Attributes((Organizations.Guessed, "fonction")) } : null;
            if (ministry is not null)
                yield return ministry;
            // Le décret dit que la personne exerçait cette fonction le jour où il est signé.
            yield return new Claim(key, locator, excerpt, "fonction")
            {
                Person = mention, Org = ministry, Title = held, Attributes = Attributes(("mesure", Kind), ("acte", title), ("signé_le", date?.Value?.ToString("yyyy-MM-dd")), ("page", decree.Details["page"]))
            };
        }
    }

    private static string? Value(XElement parent, string name) => parent.Element(name)?.Value is { } text && Spaces().Replace(text, " ").Trim() is { Length: > 0 } value ? value : null;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\bpris en application de l['’]article 2(?:-[12])? du décret n° ?59-178\b|\babrogeant (?:le|des) décrets?\b.*\bdu décret n° ?59-178\b", Options)]
    private static partial Regex Recusal();

    [GeneratedRegex(@"\ADécret n° ?(?<number>\d{4}-\d+)\b", Options)]
    private static partial Regex Numbered();

    [GeneratedRegex(@"\ADécret n° ?\d{4}-\d+ du (?<date>\d{1,2}(?:er)? \p{L}+ \d{4})", Options)]
    private static partial Regex Signed();

    [GeneratedRegex(@"\bdécret n° ?(?<number>(?:19|20)\d{2}-\d+) du \d", Options)]
    private static partial Regex Cited();

    [GeneratedRegex(@"\b(?:est|sont) abrogés?\b", Options)]
    private static partial Regex Repeals();

    [GeneratedRegex(@"\bne connaît pas\b|\bne connaissent pas\b", Options)]
    private static partial Regex Away();

    [GeneratedRegex(@"\A(?:le|la)\s+", Options)]
    private static partial Regex Leading();
}
