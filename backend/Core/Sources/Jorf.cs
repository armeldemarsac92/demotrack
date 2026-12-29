using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Journal officiel : les nominations et fins de fonctions. Le LLM lit chaque acte nominatif. En attendant sa réponse, des motifs en reconnaissent une partie :
// leur liste n'est plus étendue.
internal sealed partial class Jorf : Source
{
    private const string Folder = "https://echanges.dila.gouv.fr/OPENDATA/JORF/";
    private const string Holder = @"(?-i:(?<civility>M\.|Mme)\s+(?<name>\p{Lu}[\p{L}\p{M}'’\-]*(?:\s+(?:(?:de|du|des|la|le|van|von)\s+)*(?:d['’]\s*)?\p{Lu}[\p{L}\p{M}'’\-]*)+))";
    private const string Day = @"[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4}";
    private const string Job = @"(?:directeur|directrice|conseiller|conseillère|chef|cheffe|secrétaire|chargé de mission|chargée de mission|responsable|attaché|attachée|porte-parole)\b";
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    internal override string Name => "jorf";
    internal override string License => "Licence ouverte 2.0 · Journal officiel, Légifrance / DILA";
    internal override int ReaderVersion => 21;
    internal override bool Sendable => true;
    internal override bool Asks => true;
    internal override string? Keeping => $"SELECT ((details->>'correction')::jsonb || jsonb_build_object('Document', document_id))::text FROM core.activity WHERE source = 'jorf' AND kind = '{JorfCorrection.Kind}' UNION ALL {JorfCited.Asking}";

    // Le stock le plus récent, puis chaque édition publiée depuis.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = Archives().Matches(await client.GetStringAsync(Folder, token))
            .Select(m => (File: m.Value, Stock: m.Groups["stock"].Success, Time: m.Groups["time"].Value)).Distinct().ToArray();
        var stock = files.Where(f => f.Stock).MaxBy(f => f.Time, StringComparer.Ordinal);
        if (stock.File is null)
            throw new InvalidDataException("Aucun stock dans le dossier du Journal officiel.");
        return [.. files.Where(f => f == stock || !f.Stock && string.CompareOrdinal(f.Time, stock.Time) > 0)
            .OrderBy(f => f.Time, StringComparer.Ordinal)
            .Select(f => new RemoteFile(f.File.Replace(".tar.gz", ""), Folder + f.File, DateOnly.ParseExact(f.Time[..8], "yyyyMMdd"), Archived: true))];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        // Les rectificatifs connus sont du JSON, les textes cités par d'autres sources ne le sont pas.
        var corrections = JorfRows.Load(edition.Kept.Where(k => k[0] == '{'));
        var cited = JorfCited.Load(edition.Kept.Where(k => k[0] != '{'));
        var ministers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        using var tar = new TarReader(new GZipStream(content, CompressionMode.Decompress));
        while (tar.GetNextEntry() is { } entry)
        {
            // La fiche d'un texte précède ses articles.
            var version = entry.Name.Contains("texte/version/", StringComparison.Ordinal);
            if (entry.DataStream is null || !version && !entry.Name.Contains("article/", StringComparison.Ordinal))
                continue;
            var bytes = new MemoryStream();
            entry.DataStream.CopyTo(bytes);
            // Un tri rapide avant d'ouvrir le XML : le stock contient des millions d'articles, surtout des textes généraux.
            var text = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
            bytes.Position = 0;
            if (version)
            {
                if (text.IndexOf(" cabinet d"u8) >= 0 && text.IndexOf("<SIGNATAIRES>"u8) >= 0 && JorfCabinet.Signature(XElement.Load(bytes)) is var (signed, minister))
                    ministers[signed] = minister;
                continue;
            }
            if (text.IndexOf("nature=\"ARRETE\""u8) < 0 && text.IndexOf("nature=\"DECRET\""u8) < 0 && text.IndexOf("nature=\"DECISION\""u8) < 0)
                continue;
            foreach (var row in ReadArticle(XElement.Load(bytes), corrections, cited, ministers))
                yield return row;
        }
    }

    private static IEnumerable<Row> ReadArticle(XElement element, ILookup<(string, string?), JorfCorrection> corrections, ILookup<string, Cited> cited, Dictionary<string, PersonMention> ministers)
    {
        var id = element.Element("META")?.Element("META_COMMUN")?.Element("ID")?.Value;
        var act = element.Element("CONTEXTE")?.Element("TEXTE");
        var textId = act?.Attribute("cid")?.Value;
        var title = Clean(act?.Elements("TITRE_TXT").FirstOrDefault(t => t.Attribute("id_txt")?.Value == textId)?.Value ?? "");
        var lines = Lines(element.Element("BLOC_TEXTUEL")?.Element("CONTENU"));
        if (id is null || textId is null || Known(act!.Attribute("date_publi")?.Value) is not { Length: >= 4 } published)
            yield break;
        foreach (var row in JorfPowers.Read(new(id, textId, title, null, null, published, lines)))
            yield return row;
        // Le registre des déports donne le numéro du décret, pas son article.
        if (Deports.Number(title) is { } number)
            yield return new Activity(id, id, Addresses.Without(string.Join(' ', lines)) is var full && full.Length > 600 ? full[..600] + " …" : full, Deports.Article, title)
            {
                Starts = SourceDate.Parse(published), Details = new Dictionary<string, string> { ["numéro"] = number, ["texte"] = textId, ["page"] = $"https://www.legifrance.gouv.fr/jorf/article_jo/{id}" }
            };
        if (!JorfActs.NamesSomeone(act.Attribute("nature")?.Value, title, lines))
        {
            var text = new JorfArticle(id, textId, title, Nor(), Known(act.Attribute("date_signature")?.Value), published, lines);
            if (JorfMoves.ReadEffect(text) is { } effect)
                yield return effect;
            foreach (var row in JorfDelegations.Is(title) ? JorfCited.ReadDelegations(text, lines, cited[textId]) : JorfCited.Read(text, lines, cited[textId]))
                yield return row;
            // Un texte d'organisation ne nomme personne : chaque article n'est envoyé qu'une fois.
            if (act.Attribute("nature")?.Value is "DECRET" or "ARRETE" && JorfMoves.Concerns(title, lines) && JorfMoves.Ask(title, lines, text.Year) is { Count: > 0 } questions)
                yield return new ToRead($"{id}:organisation", id, text.Year, title, lines)
                {
                    Scope = "organisation, ", Questions = questions,
                    Rows = answers => JorfMoves.Write(text, answers.SelectMany(answer => JorfMoves.Check(title, lines, text.Year, answer)))
                };
            yield break;
        }

        (title, var kept) = JorfReading.WithoutBirth(title, lines, int.Parse(published[..4], CultureInfo.InvariantCulture));
        var article = new JorfArticle(id, textId, title, Nor(), Known(act.Attribute("date_signature")?.Value), published, [.. kept]) { Minister = ministers.GetValueOrDefault(textId) is { } minister ? minister with { Key = $"{id}:signataire" } : null };
        if (JorfRows.ReadCorrection(article) is { } correction)
        {
            yield return JorfRows.Write(correction, article);
            yield break;
        }
        // L'acte est relu tel que ses rectificatifs le corrigent.
        var applied = corrections[(JorfRows.Act(title), article.Signed)].ToArray();
        string[] corrected = [.. article.Lines.Select(line => applied.SelectMany(c => c.Changes).Aggregate(line, JorfRows.Correct))];
        yield return new ToRead(id, id, article.Year, title, corrected)
        {
            Questions = JorfReading.Ask(title, corrected, article.Year),
            Rows = answers => JorfRows.Write(article, answers.SelectMany(answer => JorfReading.Check(title, corrected, article.Year, answer)), applied),
            Meanwhile = [.. Recognized(article, act.Attribute("nature")!.Value)]
        };

        string? Nor() => act.Attribute("nor")?.Value.Trim() is { Length: 12 } code ? code : null;
    }

    // En attendant la réponse du LLM : ce que savent lire des motifs écrits à la main.
    private static IEnumerable<Row> Recognized(JorfArticle article, string nature)
    {
        var government = nature == "DECRET" && GovernmentTitle().IsMatch(article.Title);
        if (ExcludedScope().IsMatch(article.Title) || !government && !ActTitle().IsMatch(article.Title) && !CabinetTitle().IsMatch(article.Title))
            return [];
        var measures = (government ? ReadGovernment(article.Lines) : ReadMeasures(article.Lines)).Select(measure =>
        {
            var (given, family) = Split(Clean(measure.Person.Groups["name"].Value));
            return new JorfMeasure(measure.Line, measure.End, measure.Person.Groups["civility"].Value, given, family,
                measure.Person.Groups["quality"] is { Success: true } quality ? quality.Value.Trim() : null, measure.Title, null, false, null, measure.Date, null);
        }).ToArray();
        return measures.Length == 0 ? [new Rejection(article.Id, article.Id, "acte nominatif sans mesure reconnue")] : JorfRows.Write(article, measures);
    }

    private sealed record Measure(int Line, Match Person, string Title, string? Date, bool End = false, string? Heading = null);

    private static IEnumerable<Measure> ReadMeasures(string[] lines)
    {
        string? heading = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length > 700 || ExcludedScope().IsMatch(line))
            {
                heading = null;
                continue;
            }
            if (CabinetHeading().IsMatch(line))
            {
                heading = line;
                continue;
            }
            var match = Appointment().Match(line);
            var end = !match.Success;
            if (end)
                match = EndOfOffice().Match(line);
            var institutional = match.Success && InstitutionalRole().IsMatch(match.Groups["role"].Value);
            if (institutional || match.Success && (heading is null || end))
            {
                heading = null;
                if (institutional)
                    yield return new(i, match, Role(match), EffectiveDate(line), end);
            }
            // Sous un titre de cabinet : « X est nommé conseiller » ou « X, conseiller ».
            else if (heading is not null && (match.Success ? match : CabinetMember().Match(line)) is { Success: true } member)
                yield return new(i, member, $"{Role(member)} {CabinetName().Match(heading).Value}",
                    AnyDate().IsMatch(line) ? EffectiveDate(line) : EffectiveDate(heading), Heading: heading);
            // Un intertitre (« Pôle social : ») ne ferme pas la liste.
            else if (heading is not null && !line.EndsWith(':'))
                heading = null;
        }
    }

    private static IEnumerable<Measure> ReadGovernment(string[] lines)
    {
        string? heading = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (GovernmentHeading().IsMatch(line))
            {
                heading = line;
                continue;
            }
            var (end, delegated) = (heading?.StartsWith("Il est mis fin", StringComparison.Ordinal) == true,
                heading?.Contains("auprès du Premier ministre", StringComparison.Ordinal) == true);
            var match = Appointment().Match(line);
            var alone = match.Success;
            if (!alone && heading is not null)
                match = GovernmentMember().Match(line);
            var office = match.Success && GovernmentRole().IsMatch(match.Groups["role"].Value);
            if (!office && (alone || !match.Success || !delegated))
            {
                heading = null;
                continue;
            }
            var prefix = office ? "" : (match.Groups["civility"].Value == "Mme" ? "ministre déléguée" : "ministre délégué") + " auprès du Premier ministre, ";
            yield return new(i, match, prefix + Role(match), EffectiveDate(AnyDate().IsMatch(line) || alone ? line : heading!),
                !alone && end, alone ? null : heading);
        }
    }

    // La fonction, sans la date d'effet, la personne remplacée ni la ponctuation finale.
    private static string Role(Match match) => RoleEnd().Replace(match.Groups["role"].Value, "").Trim(' ', ',', ';', '.');

    // Une seule date d'effet, lisible, et une seule décision : sinon aucune date n'est retenue.
    private static string? EffectiveDate(string line) =>
        Effective().Matches(line) is [var only] && !CompoundDecision().IsMatch(line) && ParseDay(only.Groups["date"].Value) is not null
            ? only.Groups["date"].Value : null;

    private static DateOnly? ParseDay(string raw) => DateOnly.TryParseExact(raw.Replace("1er ", "1 ", StringComparison.Ordinal), "d MMMM yyyy",
        CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var day) ? day : null;

    private static string? Known(string? date) => date is null or "" or "2999-01-01" ? null : date;

    // « Jean DUPONT MARTIN » : le nom est en capitales. Sinon, le premier mot est le prénom.
    internal static (string Given, string Family) Split(string name)
    {
        var words = name.Split(' ');
        var upper = Array.FindIndex(words, w => w.Count(char.IsLetter) > 1 && w == w.ToUpperInvariant());
        var at = upper > 0 ? upper : 1;
        // La particule appartient au nom : « Frédéric de CARMOY ».
        while (at > 1 && char.IsLower(words[at - 1][0]))
            at--;
        return (string.Join(' ', words[..at]), string.Join(' ', words[at..]));
    }

    private static string Clean(string text) => Spaces().Replace(text, " ").Trim();

    private static string[] Lines(XElement? content)
    {
        var text = new StringBuilder();
        foreach (var node in content?.DescendantNodes() ?? [])
            if (node is XText value)
                text.Append(value.Value.Replace('\r', ' ').Replace('\n', ' '));
            else if (node is XElement { Name.LocalName: "p" or "div" or "br" or "li" })
                text.Append('\n');
        return [.. text.ToString().Split('\n').Select(Clean).Where(l => l.Length > 0)];
    }

    [GeneratedRegex(@"(?:(?<stock>Freemium_jorf_global_)|JORF_)(?<time>\d{8}-\d{6})\.tar\.gz")]
    private static partial Regex Archives();

    [GeneratedRegex(@"\s+", Options)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\b(?:portant (?:nomination|cessation de fonctions)|mettant fin aux fonctions)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex ActTitle();

    [GeneratedRegex(@"relatif à la composition du cabinet du Premier ministre\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetTitle();

    [GeneratedRegex(@"\b(?:relatif à la composition du Gouvernement|portant nomination (?:du Premier ministre|de la Première ministre))\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentTitle();

    [GeneratedRegex(@"\b(?:naturalisations?|nationalité|médaille|décoration|Légion d['’]honneur|ordre national du Mérite|officiers? publics? ou ministériels?|notaires?|offices? notariaux)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex ExcludedScope();

    [GeneratedRegex(@"\b(?:cour d['’]appel|cour de cassation|tribunal administratif|tribunal judiciaire|Conseil d['’][ÉE]tat|Cour des comptes|ARCOM|Société des grands projets|cabinet (?:du (?:Premier ministre|ministre)|de la ministre|(?:du|de la) secrétaire d['’][ÉE]tat(?=\z|[\s,.;:]))|préf(?:et|ète)(?: du | de | des |,)|rect(?:eur|rice) (?:de |d['’])|administration centrale|services déconcentrés|(?:délégué|directeur|directrice) interministériel(?:le)?)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex InstitutionalRole();

    [GeneratedRegex(@"\A(?:Art\. 1er\. - )?" + Holder + @"(?:, (?<quality>.+?),)? est nommée?(?:, sur proposition [^,]+,)?\s+(?<role>\S.+)", Options | RegexOptions.NonBacktracking)]
    private static partial Regex Appointment();

    [GeneratedRegex(@"\A(?:" + Holder + @"(?:, (?<quality>.+?),)? est déchargée? de ses fonctions de (?<role>\S.+)|Il est mis fin(?:, à sa demande,)? aux fonctions de " + Holder + @"(?:,\s+|\s+)(?<role>\S.+))", Options)]
    private static partial Regex EndOfOffice();

    [GeneratedRegex(@"\ASont nommée?s au cabinet (?:du|de la) (?:Premier ministre|ministre|secrétaire d['’][ÉE]tat)[^:;.!?]*:\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetHeading();

    [GeneratedRegex(@"au cabinet .+?(?=,? à compter du| *:)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetName();

    [GeneratedRegex(@"\A(?:" + Holder + @", (?:en qualité de )?(?<role>" + Job + @"[^;.!?]*)|(?<role>" + Job + @"[^;.:!?]*?) *: " + Holder + @"(?:, à compter du " + Day + @")?) *[.;]?\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex CabinetMember();

    [GeneratedRegex(@"\A(?:Sont nommée?s (?:ministres|secrétaires d['’][ÉE]tat|membres du Gouvernement)\b[^:]*|Il est mis fin(?:, [^:]*,)? aux fonctions de) *:\z", Options)]
    private static partial Regex GovernmentHeading();

    [GeneratedRegex(@"\A" + Holder + @", (?<role>[^.;!?«»]+?) *[.;]\z", Options)]
    private static partial Regex GovernmentMember();

    [GeneratedRegex(@"\A(?:garde des sceaux, )?(?:ministre|premi(?:er|ère) ministre|haute?-commissaire|secrétaire d['’][ÉE]tat)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentRole();

    [GeneratedRegex(@",? (?:à compter d[ue]|pour une durée|avec une période probatoire|en remplacement d|en succession de|en lieu et place de).*\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex RoleEnd();

    [GeneratedRegex(@"\bà compter du (?<date>" + Day + @")\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Effective();

    [GeneratedRegex(@"\b(?:à compter|à partir|avec effet|" + Day + @")\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex AnyDate();

    [GeneratedRegex(@"\b(?:et chargée? des fonctions|et nommée?|jusqu['’]au)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex CompoundDecision();
}
