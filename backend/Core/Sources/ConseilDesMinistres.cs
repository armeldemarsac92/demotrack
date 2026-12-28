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
        [2022] = "1102 1110 1129 1207 1222",
        [2023] = "0104 0111 0118 0123 0208 0215 0222 0308 0315 0322 0328 0404 0413 0419 0426 0503 0510 0516 0524 0530 0607 0614 0621 0628 0705 0713 0721 0726 0830 0906 0913 0920 0927 1004 1011 1018 1031 1108 1115 1122 1206 1212 1220",
        [2024] = "0112 0117 0124 0129 0207 0214 0228 0306 0313 0320 0403 0410 0417 0424 0503 0515 0521 0531 0612 0619 0626 0703 0716 0923",
        [2025] = "0103 0108 0115 0122 0129 0205 0213 0219 0305 0312 0319 0326 0402 0409 0416 0421 0428 0507 0515 0523 0612 0619 0702 0711 0716 0723 0730 0827 0903 1014 1022 1029 1110 1119 1126 1202 1210 1217 1222",
        [2026] = "0105 0114 0119 0128 0204 0211 0225 0304 0311 0318 0325 0408 0415 0422 0429 0506 0520 0527 0603 0610 0624 0824 0831 0910 0916 1014 1022 1028 1104 1110 1125 1202 1209 1217"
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
        // Un Conseil peut ne prendre aucune mesure individuelle.
        if (!lines.Any(l => Title().IsMatch(l)))
            throw new InvalidDataException("Cette page n'est pas un compte rendu du Conseil des ministres.");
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
    private const string Who = @"(?<civility>M\.|Mme) (?:(?:[^\p{Lu}]|Le ).*? )??(?<given>\p{Lu}[\p{L}’'-]*\p{Ll}(?:[ -]\p{Lu}[\p{L}’'-]*\p{Ll}\.?)*) (?<family>(?:(?:(?:de|du|des|la|le|von|van) |d[’'])*\p{Lu}[\p{Lu}’'-]+(?:\s+(?!\p{Ll}{4})|(?=[,. ]|\z)))+)(?=[,. ]|\z|\p{Ll})";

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

    [GeneratedRegex(@"\ACompte rendu du Conseil des ministres", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Title();

    [GeneratedRegex(@"(?:\A|\bpar )(?:M\.|Mme) ", Options)]
    private static partial Regex Named();

    [GeneratedRegex(@"\b(?:nommé|reconduit|renouvelé|maintenu)e?\b|\Ail (?:est )?mis fin aux fonctions", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Measure();

    [GeneratedRegex(@"\A" + Who + @"(?<quality>,.*?)?,? (?:est )?(?:également )?(?:nommée?|maintenue?|reconduite?|renouvelée?)(?:, pour un nouveau mandat,| en qualité de| dans (?:ses|les) fonctions (?:de|d['’]|en qualité de)| dans l['’]emploi (?:de|d['’]))? ?(?!dans )(?<office>[\p{L}«].+)\z", Options)]
    private static partial Regex Appointed();

    [GeneratedRegex(@"\A(?<ended>[Ii]l (?:est )?mis fin aux fonctions)(?:, sur sa demande,)? (?:de |d['’])(?<office>.+?),? exerc[ée]es par " + Who, Options)]
    private static partial Regex Ended();

    [GeneratedRegex(@",? (?:[àa] compter du|à partir du|à la date du|jusqu['’]au|pour une (?:durée|période)|au-delà de|en remplacement de|en sus de) .*\z|,? et (?:est élevée?|prend les?) .*\z", Options)]
    private static partial Regex Cut();

    [GeneratedRegex(@"\b[àa] (?:compter|partir) du (?<date>\d{1,2}(?:er)? \p{L}+ \d{4})", Options)]
    private static partial Regex From();

    // « FrançoisXavier » : le site a perdu le trait d'union.
    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})", Options)]
    private static partial Regex Hyphen();
}
