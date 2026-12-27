using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les mesures individuelles des comptes rendus du Conseil des ministres, publiés par l'Élysée. Une nomination y est annoncée avant son décret.
// L'organisme n'est pas donné à part : le calcul réunit l'annonce au décret qui dit la même fonction au même moment.
internal sealed partial class ConseilDesMinistres : Source
{
    // L'attribut d'un fait que seule une annonce dit : le décret n'est pas encore paru, ou n'est pas relié.
    internal const string Announced = "annonce";
    private const string Site = "https://www.elysee.fr", News = "/toutes-les-actualites", Block = "mesure individuelle";
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // La page des actualités ne montre que les dernières semaines. Les comptes rendus plus anciens, par année : mois et jour.
    private static readonly IReadOnlyDictionary<int, string> Past = new Dictionary<int, string>
    {
        [2026] = "1217"
    };

    internal override string Name => "conseil-des-ministres";
    internal override string License => "Licence ouverte · elysee.fr";
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var recent = Reports().Matches(await client.GetStringAsync(Site + News, token)).Select(m => m.Value).Distinct().Select(File).ToArray();
        var past = Past.SelectMany(y => y.Value.Split(' ').Select(day => File(Address(DateOnly.ParseExact($"{y.Key}{day}", "yyyyMMdd"))))).ToArray();
        // Un ancien compte rendu retiré du site n'empêche pas de lire les récents.
        using var oldest = await client.GetAsync(past[0].Url, HttpCompletionOption.ResponseHeadersRead, token);
        return [.. (oldest.IsSuccessStatusCode ? past : []).Concat(recent).DistinctBy(f => f.PublishedOn)];
    }

    private static RemoteFile File(string url)
    {
        var on = DateOnly.ParseExact(Reports().Match(url).Groups["on"].Value, "yyyy/MM/dd");
        return new($"{on:yyyy-MM-dd}", url, on, Archived: true);
    }

    private static string Address(DateOnly on)
    {
        var month = Names.Label(on.ToString("MMMM", CultureInfo.GetCultureInfo("fr-FR")));
        return $"{Site}/emmanuel-macron/{on.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}/compte-rendu-du-conseil-des-ministres-du-{(on.Day == 1 ? "1er" : on.Day)}-{month}-{on.Year}";
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var reader = new StreamReader(content);
        var page = WebUtility.HtmlDecode(Tag().Replace(Break().Replace(Hidden().Replace(reader.ReadToEnd(), ""), "\n"), ""));
        // La page donne le texte deux fois : dans l'article, puis à côté du PDF.
        var lines = page.Split('\n').Select(l => Spaces().Replace(l, " ").Trim(' ', '-', '–', '•', ';', '.', '‐')).Where(l => l.Length > 0).Distinct().ToArray();
        if (!lines.Any(l => Heading().IsMatch(l)))
            throw new InvalidDataException("Le compte rendu du Conseil des ministres a changé de forme : aucune partie sur les mesures individuelles.");
        foreach (var line in lines.Where(l => Named().IsMatch(l) && Measure().IsMatch(l)))
        {
            var key = $"{edition.ExternalId}:{Ids.From(line):N}";
            var said = Appointed().Match(line) is { Success: true } appointed ? appointed : Ended().Match(line);
            if (!said.Success)
            {
                yield return new Rejection(key, Block, "mesure sans fonction ou sans nom lisible");
                continue;
            }
            var ends = said.Groups["ended"].Success;
            var (given, family) = (Hyphen().Replace(said.Groups["given"].Value.Trim(), "-"), said.Groups["family"].Value.Trim());
            var office = Cut().Replace(said.Groups["office"].Value, "").Trim(' ', ',');
            var from = From().Match(line) is { Success: true } effect ? JorfRows.Day(effect.Groups["date"].Value) : null;
            var person = new PersonMention(key, Block, line, $"{given} {family}", given, family)
            {
                Civility = said.Groups["civility"].Value, Attributes = Attributes(("qualité", ends ? office : said.Groups["quality"].Value.Trim(' ', ',')))
            };
            yield return person;
            yield return new Claim(key, Block, line, "fonction")
            {
                Person = person, Title = office, Starts = ends ? null : from, Ends = ends ? from : null,
                Attributes = Attributes(("mesure", ends ? "fin de fonctions" : "nomination"), (Announced, "oui"), ("signé_le", edition.ExternalId), ("page", edition.Url),
                    ("acte", $"Compte rendu du Conseil des ministres du {edition.Date.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"))}"))
            };
        }
    }

    // « M. l'ingénieur général de l'armement Alexandre BAROUH » : le prénom est écrit juste avant le nom en capitales.
    private const string Who = @"(?<civility>M\.|Mme) (?:[^A-Z].*? )??(?<given>\p{Lu}[\p{L}’'-]*\p{Ll}(?:[ -]\p{Lu}[\p{L}’'-]*\p{Ll}\.?)*) (?<family>(?:(?:de|du|des|d[’']|la|le|von|van) ?)*\p{Lu}{2}[\p{Lu}’' -]*|(?:(?:de|du|des|la|le) )*(?:d[’'])?\p{Lu}[’']\p{Lu}[\p{Lu}’' -]+)(?=[, ]|\z)";

    [GeneratedRegex(@"https://www\.elysee\.fr/[a-z-]+/(?<on>\d{4}/\d{2}/\d{2})/compte-rendu-du-conseil-des-ministres-du-[a-z0-9-]+", Options)]
    private static partial Regex Reports();

    [GeneratedRegex(@"<(script|style)\b.*?</\1>", Options | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"</(?:p|h\d|li|div)>|<br ?/?>", Options)]
    private static partial Regex Break();

    [GeneratedRegex("<[^>]+>", Options)]
    private static partial Regex Tag();

    [GeneratedRegex(@"[\s\u00A0\u202F]+", Options)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\Amesures? (?:d['’]ordre )?individuel", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?:\A|\bpar )(?:M\.|Mme) ", Options)]
    private static partial Regex Named();

    [GeneratedRegex(@"\best (?:re)?(?:nommé|conduit|nouvelé|maintenu)|\Ail est mis fin aux fonctions", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Measure();

    [GeneratedRegex(@"\A" + Who + @"(?<quality>,.*?)?,? est (?:nommée?|(?:reconduite?|renouvelée?|maintenue?) dans (?:ses|les) fonctions (?:de |d['’]|en qualité de )) ?(?<office>\p{L}.+)\z", Options)]
    private static partial Regex Appointed();

    [GeneratedRegex(@"\A(?<ended>[Ii]l est mis fin aux fonctions) (?:de |d['’])(?<office>.+?),? exercées par " + Who, Options)]
    private static partial Regex Ended();

    [GeneratedRegex(@",? (?:à compter du|à partir du|à la date du|jusqu['’]au|pour une (?:durée|période)|en remplacement de|en sus de) .*\z", Options)]
    private static partial Regex Cut();

    [GeneratedRegex(@"\bà (?:compter|partir) du (?<date>\d{1,2}(?:er)? \p{L}+ \d{4})", Options)]
    private static partial Regex From();

    // « FrançoisXavier » : le site a perdu le trait d'union.
    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})", Options)]
    private static partial Regex Hyphen();
}
