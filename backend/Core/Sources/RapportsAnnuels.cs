using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using Demotrack.Core.Collect;

namespace Demotrack.Core.Sources;

// Le document d'enregistrement universel des grands groupes cotés, republié par la DILA. Il décrit chaque administrateur : son parcours, ses mandats en cours et ses mandats expirés.
// Le fichier pèse jusqu'à 130 Mo, presque tout en images. Seul son texte est gardé, sans les dates de naissance ni les âges.
internal sealed partial class RapportsAnnuels : Biographies
{
    private const string Catalog = "https://www.info-financiere.gouv.fr/api/explore/v2.1/catalog/datasets/flux-amf-new-prod/exports/json";

    // Les groupes où l'État est actionnaire et ceux qui emploient d'anciens responsables, sous leur nom de dépôt. Deux rapports ne se lisent pas : il manque des lettres dans celui de Bouygues, et Renault publie ses notices en images.
    private static readonly string[] Groups =
    [
        "ACCOR", "AEROPORTS DE PARIS", "AIR FRANCE-KLM", "ALSTOM", "BNP PARIBAS", "CAPGEMINI", "CNP ASSURANCES", "COMPAGNIE DES ALPES", "CREDIT AGRICOLE S.A.",
        "EIFFAGE", "ELECTRICITE DE FRANCE", "ENGIE", "ERAMET", "EUTELSAT COMMUNICATIONS", "FDJ UNITED", "GETLINK SE", "LA POSTE", "ORANGE", "SAFRAN", "SOCIETE GENERALE",
        "THALES", "TOTALENERGIES SE", "VEOLIA ENVIRONNEMENT", "VINCI"
    ];

    // À changer avec la consigne : les rapports sont alors relus.
    private const string Version = "rapport-1";

    private const string Instructions = """
        Tu lis un passage du rapport annuel d'une société cotée : des lignes numérotées, dont la première nomme la société. Le passage peut commencer ou finir au milieu d'une notice.
        Il présente les administrateurs et les dirigeants : leur parcours, leurs mandats en cours, leurs mandats expirés.
        Relève chaque fonction professionnelle, mandat ou responsabilité qu'exerce ou qu'a exercée chacune de ces personnes, dans la société du rapport et ailleurs.
        Une ligne de réponse par personne, par fonction et par organisme : « administrateur de A et de B » donne deux lignes. Recopie les valeurs mot pour mot, sans corriger ni compléter. Une valeur que le texte ne donne pas vaut null.
        - ligne : le numéro de la ligne qui donne la fonction.
        - civilite : M. ou Mme. prenoms et nom : ceux de la personne, sans titre ni grade, même s'ils sont écrits plus haut. Si le passage ne nomme pas la personne, ne relève rien pour elle.
        - fonction : l'intitulé de la fonction, sans l'organisme quand il est nommé à part, sans les dates.
        - organisme : la société, le service, l'établissement, l'association ou le cabinet où elle s'exerce, recopié du texte, sans sa forme juridique ni son pays. Pour une fonction dans la société du rapport, le nom de cette société.
        - organisme_deduit : seulement si organisme vaut null et que la fonction désigne sans doute possible un organisme. « Maire de Laval » : « Commune de Laval ». Sinon null.
        - debut et fin : les dates de cette fonction, recopiées du texte, avec leur mois et leur jour s'ils y sont. « de 2017 à juin 2019 » : « 2017 » et « juin 2019 ». Une durée n'est pas une date. L'échéance prévue d'un mandat en cours n'est pas une fin.
        - Pour un mandat que le texte range parmi les mandats expirés, échus ou qui ont pris fin, sans donner sa date de fin : dans fin, recopie du texte le mot qui le dit, comme « expirés » ou « échus ».
        Ne relève pas : les comités internes d'un conseil ; les études et les diplômes ; les décorations ; les actions détenues ; les rémunérations ; les proches ; une carrière résumée sans fonction précise. Un passage sans fonction donne une liste vide.
        """;

    // Une notice se reconnaît à la densité de ses mandats, écrits en lignes courtes. Une résolution d'assemblée générale tient en longues lignes. Ces tailles sont en lignes, puis en caractères.
    private const int Block = 60, Quiet = 3, Passage = 10_000, Shared = 4_000, LongestLine = 2_000, LongestHead = 200;

    internal override string Name => "rapports-annuels";
    internal override string License => "Licence ouverte 2.0 · DILA, info-financiere.gouv.fr";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override bool CreatesPeople => false;
    private protected override (string Version, string Instructions) Asking => (Version, Instructions);
    private protected override int Folded => 2;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var since = DateTime.UtcNow.AddMonths(-18).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var filter = Uri.EscapeDataString($"informationdeposee_inf_stp_inf like \"300005\" and uin_dat_amf >= '{since}'");
        using var filed = JsonDocument.Parse(await client.GetStringAsync($"{Catalog}?where={filter}", token));
        var reports = filed.RootElement.EnumerateArray()
            .Where(f => Text(f, "informationdeposee_inf_lng_inf") == "Français" && Text(f, "url_de_recuperation") is { } url && Path.GetExtension(url) is ".zip" or ".xbri")
            .GroupBy(f => Text(f, "identificationsociete_iso_nom_soc") ?? "").Where(g => Groups.Contains(g.Key))
            .Select(g => g.MaxBy(f => Text(f, "uin_dat_amf"), StringComparer.Ordinal))
            .Select(f => (Group: Text(f, "identificationsociete_iso_nom_soc")!, On: DateOnly.ParseExact(Text(f, "uin_dat_amf")![..10], "yyyy-MM-dd", CultureInfo.InvariantCulture), Url: Text(f, "url_de_recuperation")!));
        return [.. reports.OrderBy(r => r.Group, StringComparer.Ordinal).Select(r => new RemoteFile($"{r.Group} {r.On.Year}", r.Url, r.On, Archived: true))];
    }

    internal override async Task<Stream> OpenAsync(HttpClient client, RemoteFile file, CancellationToken token)
    {
        using var zip = OpenZip(await client.GetStreamAsync(file.Url, token));
        var report = zip.Entries.Where(e => Path.GetExtension(e.Name) is ".xhtml" or ".html").MaxBy(e => e.Length) ?? throw new InvalidDataException($"{file.Url} n'a plus de page à lire.");
        using var reader = new StreamReader(report.Open(), Encoding.UTF8);
        return new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', Extract(await reader.ReadToEndAsync(token), file.PublishedOn!.Value.Year))));
    }

    private protected override IEnumerable<Notice> Open(string content, Edition edition)
    {
        var group = edition.ExternalId[..edition.ExternalId.LastIndexOf(' ')];
        var title = $"Rapport annuel de {group}";
        var lines = Notices(content.Split('\n'));
        return lines.Count == 0 ? throw new InvalidDataException($"Aucune notice d'administrateur dans le rapport de {group}.") : [new(edition.ExternalId, edition.Url, title, edition.Date, [title, .. lines])];
    }

    // Des passages qui se recouvrent : une notice coupée à la fin de l'un est entière dans le suivant. La première ligne, qui nomme la société, ouvre chacun d'eux.
    private protected override IEnumerable<string> Inputs(Notice notice)
    {
        for (var from = 1; from < notice.Lines.Count;)
        {
            var to = from;
            for (var size = 0; to < notice.Lines.Count && (size += notice.Lines[to].Length) <= Passage || to == from; to++) ;
            yield return $"{Numbered(notice, 0, 1)}\n{Numbered(notice, from, to)}";
            if (to == notice.Lines.Count)
                yield break;
            var next = to;
            for (var size = 0; next > from + 1 && (size += notice.Lines[next - 1].Length) <= Shared; next--) ;
            from = next;
        }
    }

    // Les lignes d'un rapport, sans ce qui donne l'âge d'une personne.
    internal static IEnumerable<string> Extract(string html, int year)
    {
        using var page = Parse(Embedded().Replace(html, ""));
        return WithoutAge(string.Join('\n', Lines(page.Body!).Select(Clean).Where(l => l.Length > 0)), year).Split('\n').Select(Clean).Where(l => l.Length > 0);
    }

    // Une date de naissance est parfois coupée en deux lignes, ou seule dans sa case. Un jour précis vieux de trente ans n'est presque jamais celui d'une nomination : il part aussi.
    internal static string WithoutAge(string text, int year)
    {
        text = Birth().Replace(text, "");
        text = Days().Replace(text, m => int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture) <= year - 30 ? "" : m.Value);
        return Ages().Replace(text, "");
    }

    private static IEnumerable<string> Lines(IElement body)
    {
        var parts = new List<string>();
        foreach (var node in body.Descendants())
            if (node is IText text && text.ParentElement?.LocalName is not ("script" or "style" or "ix:hidden"))
                parts.Add(text.Data.Replace('\n', ' '));
            else if (node is IHtmlElement { LocalName: "div" or "p" or "li" or "tr" or "td" or "th" or "br" or "table" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" })
            {
                foreach (var line in Flush())
                    yield return line;
                parts.Clear();
            }
        foreach (var line in Flush())
            yield return line;

        // Certains rapports mettent toute une page dans un seul bloc : chaque morceau de texte y est une ligne.
        IEnumerable<string> Flush() => parts.Sum(p => p.Length) > LongestLine ? parts : [string.Concat(parts)];
    }

    // Le passage du rapport où les notices se suivent : le plus dense en repères, malgré quelques pages d'autre chose.
    internal static IReadOnlyList<string> Notices(IReadOnlyList<string> lines)
    {
        var blocks = lines.Chunk(Block).Select(b => b.Where(l => l.Length <= LongestHead).ToArray())
            .Select(b => (Heads: b.Count(l => Head().IsMatch(l)), Offices: b.Count(l => Office().IsMatch(l)))).ToArray();
        var (best, start, end) = (0, 0, 0);
        for (var first = 0; first < blocks.Length; first++)
        {
            if (!Dense(first))
                continue;
            var last = first;
            for (var i = first; i < blocks.Length && i - last <= Quiet + 1; i++)
                if (Dense(i))
                    last = i;
            var heads = blocks[first..(last + 1)].Sum(b => b.Heads);
            if (heads > best)
                (best, start, end) = (heads, first, last + 1);
            first = last;
        }
        return [.. lines.Skip(start * Block).Take((end - start) * Block)];

        bool Dense(int i) => blocks[i].Offices >= 6 || blocks[i].Heads >= 2;
    }

    private const string Month = "(?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)";
    private const string Day = @"(?:\d{1,2}\s*(?:er)?\s+" + Month + @"\s+(?<year>\d{4})|\d{1,2}\s*[/.]\s*\d{1,2}\s*[/.]\s*(?<year>\d{4}))";

    [GeneratedRegex(@"(?<=[""'(])data:[^""')]*")]
    private static partial Regex Embedded();

    [GeneratedRegex(@"(?<=\b(?:née?(?:\(e\))?|naissance)\b[^\d\n]{0,40}\n?[^\d\n]{0,40})(?:" + Day + @"|(?:" + Month + @"\s+)?(?:19|20)\d{2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Birth();

    [GeneratedRegex(@"(?<!\d)" + Day + @"(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Days();

    [GeneratedRegex(@"\(?(?<!\d)[2-9]\d\s+ans\b\)?|(?<=\bâge\s*:?\s*\n?\s*)\d{2}(?!\d)|^\d{2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Ages();

    // Ce qui ouvre ou structure une notice.
    [GeneratedRegex(@"\b(?:mandats?|fonctions?)\b.{0,60}?(?:en cours|exerc|échus|expir|pris fin|cinq dernières)|\bnée?\b|\bnaissance\b|\bnationalité\b|^âge", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Head();

    [GeneratedRegex(@"^\W*(?:u |en france|à l.étranger|président|administrat|membre d|direct(?:eur|rice) |vice|représentant|censeur|gérant|mandats?\b|autres (?:mandats|fonctions)|fonctions?\b|néant)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Office();
}
