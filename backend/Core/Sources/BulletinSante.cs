using System.Globalization;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le bulletin officiel de la Santé, de 2009 à juin 2025 : les arrêtés et les décisions que le Journal officiel ne publie pas. Avant 2009, les pages ont deux colonnes que rien ne sépare sûrement.
// Le PDF est découpé en actes. Chacun est ensuite lu comme un article du Journal officiel, par le même code et la même consigne.
internal sealed partial class BulletinSante : Source
{
    private const string Site = "https://sante.gouv.fr", Yearly = $"{Site}/bulletin-officiel-sante-protection-sociale-solidarite-annee-";
    private const int FirstYear = 2009, LastYear = 2025;
    // Un titre tient en quelques lignes, et la suite de l'acte commence aussitôt après.
    private const int LongestTitle = 10, Opening = 8;

    internal override string Name => "bulletin-sante";
    internal override string License => "Licence ouverte 2.0 · ministère de la Santé";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override bool Sendable => true;
    internal override bool Asks => true;
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = new List<RemoteFile>();
        for (var year = FirstYear; year <= LastYear; year++)
            files.AddRange(Bulletin().Matches(await client.GetStringAsync($"{Yearly}{year}", token)).DistinctBy(m => m.Groups["name"].Value)
                .Select(m => new RemoteFile(m.Groups["name"].Value, Site + m.Groups["path"].Value, Archived: true)));
        return files;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        var paragraphs = PdfText.Read(copy.ToArray(), Running());
        var year = Year().Match(edition.ExternalId).Value;
        var published = paragraphs.TakeWhile(p => p.Page <= 3).Select(p => Date(p.Text)).FirstOrDefault(d => d is not null && d[..4].CompareTo(year) >= 0) ?? year;
        foreach (var act in Acts(paragraphs, edition, published))
            foreach (var row in ReadAct(act))
                yield return row;
    }

    private static IEnumerable<Row> ReadAct(JorfArticle act)
    {
        // L'agrément d'un praticien ou d'un laboratoire n'est pas un poste.
        if (IsLicence(act.Title))
            yield break;
        if (JorfDelegations.Is(act.Title))
        {
            foreach (var row in JorfCited.ReadDelegations(act, [.. act.Lines.Select(Tidy)], [], Delegating(act)))
                yield return row;
            yield break;
        }
        var nature = act.Title.StartsWith("Arr", StringComparison.OrdinalIgnoreCase) ? "ARRETE" : "DECISION";
        if (!JorfActs.NamesSomeone(nature, act.Title, act.Lines))
            yield break;
        var (title, kept) = JorfReading.WithoutBirth(act.Title, act.Lines, act.Year);
        var article = act with { Title = title, Lines = [.. kept] };
        yield return new ToRead(article.Id, article.Id, article.Year, title, article.Lines)
        {
            Scope = "bulletin, ", Questions = JorfReading.Ask(title, article.Lines, article.Year),
            Rows = answers => JorfRows.Write(article, answers.SelectMany(answer => JorfReading.Check(title, article.Lines, article.Year, answer)))
        };
    }

    // Un acte commence par son titre daté, puis « NOR : », l'autorité ou le premier visa. Le même titre cité dans un sommaire ou une liste n'a rien de cela.
    internal static IEnumerable<JorfArticle> Acts(IReadOnlyList<Paragraph> paragraphs, Edition edition, string published)
    {
        var heads = Enumerable.Range(0, paragraphs.Count).Select(at => Head(paragraphs, at)).OfType<(int At, int Body, string Title, string? Nor)>().ToArray();
        for (var i = 0; i < heads.Length; i++)
        {
            var (at, body, title, nor) = heads[i];
            var end = i + 1 < heads.Length ? heads[i + 1].At : paragraphs.Count;
            end = Enumerable.Range(body, Math.Max(0, end - body)).FirstOrDefault(p => Other().IsMatch(paragraphs[p].Text), end);
            // Une circulaire ou une instruction n'est pas lue, mais elle ferme l'acte précédent.
            if (body >= end || !Act().IsMatch(title))
                continue;
            var id = $"{edition.ExternalId}-p{paragraphs[at].Page}-{heads[..i].Count(h => paragraphs[h.At].Page == paragraphs[at].Page) + 1}";
            yield return new(id, nor ?? id, title, nor, Date(title), published, [.. paragraphs.Skip(body).Take(end - body).Select(p => p.Text).Where(t => !Visa().IsMatch(t))]) { Address = $"{edition.Url}#page={paragraphs[at].Page}" };
        }
    }

    private static (int, int, string, string?)? Head(IReadOnlyList<Paragraph> paragraphs, int at)
    {
        if (!Document().IsMatch(paragraphs[at].Text))
            return null;
        var title = new List<string>();
        for (var next = at; next < paragraphs.Count && next < at + LongestTitle; next++)
        {
            var text = paragraphs[next].Text;
            var code = Nor().Match(text);
            if (code.Success || next > at && Authority().IsMatch(text))
            {
                // Le numéro suit parfois le titre sur la même ligne.
                title.Add(code.Success ? text[..code.Index].Trim() : "");
                var nor = code.Success ? code.Groups["code"].Value.Replace(" ", "") : null;
                var full = Stuck().Replace(string.Join(' ', title), "$1 $2").Trim();
                var visa = nor is not null || paragraphs.Skip(next).Take(Opening).Any(p => Visa().IsMatch(p.Text));
                return Date(full) is null || !visa ? null : (at, next + 1, full, nor);
            }
            if (Leaders().IsMatch(text) || next > at && Document().IsMatch(text))
                return null;
            title.Add(text);
        }
        return null;
    }

    // « Délégation de signature au sein de Santé publique France, l'Agence… », ou l'autorité qui ouvre l'acte : « Le président de l'Établissement français du sang, ».
    private static string? Delegating(JorfArticle act) =>
        new[] { Within().Match(act.Title), act.Lines.Length == 0 ? Match.Empty : Chief().Match(act.Lines[0]) }.FirstOrDefault(m => m.Success)?.Groups["body"].Value.Trim(' ', '.');

    // « M. X, directeur, ci-après dénommé « le directeur », délègue à » : la fonction s'arrête à la première virgule.
    private static string Tidy(string line) => Alias().Replace(line, " ; ");

    internal static bool IsLicence(string title) => Licence().IsMatch(title);

    private static string? Date(string text) => Day().Match(text) is { Success: true } day
        && DateOnly.TryParseExact(day.Value.Replace("1er", "1", StringComparison.Ordinal), "d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"href=""(?<path>/sites/sante-gouv/files/[0-9-]+/(?<name>bo-[0-9]{4}-[0-9a-z_-]+)\.pdf)""", RegexOptions.IgnoreCase)]
    private static partial Regex Bulletin();

    // Le haut et le bas de chaque page.
    [GeneratedRegex(@"\A(?:BO Santé\b|Bulletin officiel Santé\b.*\bPage|[−–-] ?\d+ ?[−–-]\z|\d+\z)")]
    private static partial Regex Running();

    [GeneratedRegex(@"\b[0-9]{4}\b")]
    private static partial Regex Year();

    [GeneratedRegex(@"\A(?:Arrêté|Décision|Délibération|Circulaire|Instruction|Note|Avis|Convention|Avenant|Protocole|Décret|Lettre|Rapport|Liste|Recommandation)\b")]
    private static partial Regex Document();

    // Une note ou une circulaire, dont le titre est en capitales.
    [GeneratedRegex(@"\A(?:CIRCULAIRE|INSTRUCTION|NOTE)\b")]
    private static partial Regex Other();

    [GeneratedRegex(@"\A(?:Arrêté|Décision|Délibération)\b")]
    private static partial Regex Act();

    [GeneratedRegex(@"\bNOR ?: ?(?<code>[A-Z]{4} ?[0-9]{7} ?[A-Z])\b")]
    private static partial Regex Nor();

    // « Le directeur général de l'agence, », « La ministre des solidarités, », « Vu le code ».
    [GeneratedRegex(@"\A(?:(?:L[ea]s? |L['’])\p{L}.*,\z|Vu\s)")]
    private static partial Regex Authority();

    [GeneratedRegex(@"\A(?:Vu\s|Décide\b|Arrête\b|Sur proposition)")]
    private static partial Regex Visa();

    [GeneratedRegex(@"\b(?:agréments?|autorisations?|habilitations?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Licence();

    [GeneratedRegex(@"\bdélégations?\b.*?\bsignatures?\s+(?:au sein d(?:e |u |['’])|à |au )(?:la |l['’]|le )?(?<body>\p{Lu}[^,(]+)")]
    private static partial Regex Within();

    [GeneratedRegex(@"\A(?:L[ea] |L['’])(?:direct|présid|administrat)\p{L}+(?: \p{Ll}+)*? (?:de la |de l['’]|du |de |d['’])(?<body>(?:\p{Lu}|agence|caisse|centre|école|établissement|institut|fonds)[^,]+),?\z")]
    private static partial Regex Chief();

    [GeneratedRegex(@",?\s+(?:délègue\b|ci-après dénommée?s?\b)")]
    private static partial Regex Alias();

    // Les points de suite d'un sommaire.
    [GeneratedRegex(@"(?:\. ?){5}")]
    private static partial Regex Leaders();

    [GeneratedRegex(@"\b(?:1er|[0-9]{1,2}) (?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre) [0-9]{4}")]
    private static partial Regex Day();

    // « du 8 juin 2015portant ».
    [GeneratedRegex(@"([0-9]{4})(\p{Ll})")]
    private static partial Regex Stuck();
}
