using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Une notice : son adresse, son titre, son jour de publication et ses lignes, dont la première est le titre.
internal sealed record Notice(string Key, string Page, string Title, DateOnly? Published, IReadOnlyList<string> Lines);

// Les parcours et les nominations publiés par des sites officiels. Un seul lecteur : chaque site ne dit que où sont ses notices et comment les ouvrir.
internal abstract partial class Biographies : Source
{
    // À changer avec la consigne ou le format : les notices sont alors relues.
    private const string Version = "notice-1";
    private const int LongestExcerpt = 600;

    private const string Instructions = """
        Tu lis une page officielle : ses lignes numérotées, dont la première est le titre. C'est la notice d'une personne, un communiqué de nomination ou la composition d'une équipe.
        Relève chaque fonction professionnelle, mandat électif ou responsabilité qu'exerce ou qu'a exercée une personne à qui la page est consacrée, qu'elle nomme à une fonction ou qui fait partie de l'équipe.
        Une ligne de réponse par personne et par fonction. Recopie les valeurs mot pour mot, sans corriger ni compléter. Une valeur que le texte ne donne pas vaut null.
        - ligne : le numéro de la ligne qui donne la fonction.
        - civilite : M. ou Mme. prenoms et nom : ceux de la personne, sans titre ni grade, même s'ils ne sont écrits que dans le titre.
        - fonction : l'intitulé de la fonction, sans l'organisme quand il est nommé à part, sans les dates.
        - organisme : le service, l'établissement, l'entreprise, la collectivité ou le cabinet où elle s'exerce, recopié du texte.
        - organisme_deduit : seulement si organisme vaut null et que la fonction désigne sans doute possible un organisme. « Maire de Laval » : « Commune de Laval ». « Députée du Lot » : « Assemblée nationale ». Sinon null.
        - debut et fin : les dates de cette fonction, recopiées du texte, avec leur mois et leur jour s'ils y sont. « de 2017 à juin 2019 » : « 2017 » et « juin 2019 ». Une durée n'est pas une date.
        Ne relève pas : les études, les diplômes et les concours ; les décorations ; les candidatures ; les proches ; la personne remplacée ; les personnes citées pour leur opinion ; une carrière résumée sans fonction précise. Une page sans fonction donne une liste vide.
        """;

    private static readonly string[] Texts = ["civilite", "prenoms", "nom", "fonction", "organisme", "organisme_deduit", "debut", "fin"];

    private static readonly string Schema = JsonSerializer.Serialize(JorfReading.Object(("fonctions", new
    {
        type = "array",
        items = JorfReading.Object([("ligne", new { type = "integer" }), .. Texts.Select(t => (t, (object)new { type = new[] { "string", "null" } }))])
    })));

    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override int ReaderVersion => 2;
    internal override bool Sendable => true;
    internal override bool Asks => true;

    // Un texte d'une autre forme a sa propre consigne.
    private protected virtual (string Version, string Instructions) Asking => (Version, Instructions);

    // Le nombre de lignes voisines où une date peut se trouver, quand le texte coupe ses phrases.
    private protected virtual int Folded => 0;

    private protected abstract IEnumerable<Notice> Open(string content, Edition edition);

    // Les textes envoyés pour une notice, dont chaque ligne garde son numéro. Un seul suffit à une page.
    private protected virtual IEnumerable<string> Inputs(Notice notice) => [Numbered(notice, 0, notice.Lines.Count)];

    private protected static string Numbered(Notice notice, int from, int to) =>
        string.Join('\n', notice.Lines.Take(to).Select((line, i) => $"{i + 1}| {line}").Skip(from));

    internal sealed override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var reader = new StreamReader(content, Encoding.UTF8);
        foreach (var opened in Open(reader.ReadToEnd(), edition))
        {
            var notice = opened with { Lines = WithoutBirth(opened.Lines) };
            yield return new ToRead(notice.Key, notice.Key, (notice.Published ?? edition.Date).Year, notice.Title, notice.Lines)
            {
                Questions = [.. Inputs(notice).Select(input => new Question(Asking.Version, Asking.Instructions, input, Schema, 1_500 + 2 * input.Length) { Effort = "low" })],
                Rows = answers => Write(notice, answers)
            };
        }
    }

    // Chaque valeur doit figurer dans la notice, et une date sur la ligne citée. Sinon elle est effacée, et le reste de la fonction demeure.
    private IEnumerable<Row> Write(Notice notice, IEnumerable<JsonElement> answers)
    {
        var whole = JorfReading.Plain(string.Join(' ', notice.Lines));
        var agreed = $" {JorfReading.Agreed(string.Join(' ', notice.Lines))} ";
        var people = new Dictionary<string, PersonMention>();
        var seen = new HashSet<string>();
        // Deux passages qui se recouvrent rendent la même fonction, parfois avec l'organisme écrit autrement : le premier l'emporte.
        // Dans une même réponse, « administrateur de A et de B » fait deux mandats.
        var before = new Dictionary<string, int>();
        foreach (var (item, passage) in answers.SelectMany((a, passage) => a.GetProperty("fonctions").EnumerateArray().Select(item => (item, passage))))
        {
            var line = item.GetProperty("ligne").GetInt32() - 1;
            if (line < 0 || line >= notice.Lines.Count || Text("nom", whole) is not { } family || Text("prenoms", whole) is not { } given || Said("fonction", 3) is not { } title)
                continue;
            var here = JorfReading.Plain(string.Join(' ', notice.Lines.Skip(line - Folded).Take(Math.Min(line, Folded) + 1 + Folded)));
            // « Mandats expirés » : la page dit que la fonction est finie, sans dire quand.
            var over = Text("fin", whole) is { } said && !said.Any(char.IsDigit) ? said : null;
            var (starts, ends) = (Date(Text("debut", here)), Date(over ?? Text("fin", here)));
            var name = $"{given} {family}";
            var key = $"{notice.Key}:{Ids.From(Names.Label(name)):N}";
            var locator = $"{notice.Key}, ligne {line + 1}";
            var excerpt = Excerpt(notice, line, name, family);
            if (!people.TryGetValue(key, out var person))
            {
                people.Add(key, person = new PersonMention(key, locator, excerpt, name, given, family) { Civility = Value("civilite") is "M." or "M" or "Mme" ? Value("civilite")!.TrimEnd('.') is "M" ? "M." : "Mme" : null });
                yield return person;
            }
            var organization = Said("organisme", 1);
            var portfolio = organization is null ? JorfPowers.Portfolio(title) : null;
            var label = organization ?? portfolio ?? (Value("organisme_deduit") is { } deduced && JorfReading.Proven(deduced, whole) ? deduced : null);
            var held = string.Join('|', key, line + 1, Names.Label(title), starts?.Raw, ends?.Raw);
            var place = $"{key}:{Ids.From($"{line + 1}", Names.Label(title), starts?.Raw ?? "", ends?.Raw ?? "", Names.Label(label ?? "")):N}";
            before.TryAdd(held, passage);
            if (before[held] != passage || !seen.Add(place))
                continue;
            var org = label is null ? null : new OrgMention(place, locator, excerpt, label) { Attributes = Attributes((Organizations.Guessed, organization is null ? "fonction" : null)) };
            if (org is not null)
                yield return org;
            yield return new Claim(place, locator, excerpt, "fonction")
            {
                Person = person, Org = org, Title = title, Starts = starts, Ends = ends,
                Attributes = Attributes(("mesure", over is null ? null : "fin de fonctions"), ("notice", notice.Title), ("publié_le", notice.Published?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("page", notice.Page))
            };

            string? Value(string field) => item.GetProperty(field).GetString()?.Trim(' ', ',', ';') is { Length: > 0 } value ? value : null;
            string? Text(string field, string within) => Value(field) is { } value && JorfReading.Holds(within, JorfReading.Plain(value)) ? value : null;
            string? Said(string field, int passages) => Value(field) is { } value && JorfReading.Passages(JorfReading.Agreed(value).Split(' '), agreed) <= passages ? value : null;
        }
    }

    // La ligne citée, précédée de ce qui dit de qui elle parle.
    private static string Excerpt(Notice notice, int line, string name, string family)
    {
        var text = notice.Lines[line];
        if (!text.Contains(family, StringComparison.OrdinalIgnoreCase))
            text = $"{notice.Title}{(notice.Title.Contains(family, StringComparison.OrdinalIgnoreCase) ? "" : $", {name}")} : {text}";
        return text.Length > LongestExcerpt ? text[..LongestExcerpt] + " …" : text;
    }

    // Une date garde ses mots. Sans année, ou avec deux dates, elle reste sans valeur.
    internal static SourceDate? Date(string? raw)
    {
        if (raw is null)
            return null;
        if (Dates().Matches(raw) is not [var only])
            return new(raw, null, null);
        var (day, month) = (only.Groups["day"].Value, only.Groups["month"].Value.ToLowerInvariant());
        var (format, precision) = day.Length > 0 ? ("d MMMM yyyy", "day") : month.Length > 0 ? ("MMMM yyyy", "month") : ("yyyy", "year");
        return DateOnly.TryParseExact($"{day} {month} {only.Groups["year"].Value}".Trim(), format, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var value)
            ? new(raw, value, precision) : new(raw, null, null);
    }

    // Ni date de naissance ni âge ne sont envoyés ou gardés. La phrase entière part, et la date seule sur la ligne d'avant aussi : « 12 mars 1960 », puis « Naissance à Lyon ».
    internal static IReadOnlyList<string> WithoutBirth(IReadOnlyList<string> lines)
    {
        var kept = lines.Select((line, i) => i + 1 < lines.Count && Lone().IsMatch(line) && Born().IsMatch(lines[i + 1]) ? "" : line)
            .Select(line => Age().Replace(string.Join(' ', Sentences().Split(line).Where(s => !Born().IsMatch(s))), ""));
        return Dated(kept.Where(line => line.Length > 0));
    }

    // Une chronologie écrit la date, puis le fait à la ligne suivante : « 1983 », « Directeur de cabinet ». Les deux n'en font plus qu'une.
    private static List<string> Dated(IEnumerable<string> lines)
    {
        var joined = new List<string>();
        foreach (var line in lines)
            if (joined.Count > 0 && Period().IsMatch(joined[^1]))
                joined[^1] += $" : {line}";
            else
                joined.Add(line);
        return joined;
    }

    private protected static string Clean(string text) => Spaces().Replace(text, " ").Trim();

    // Les lignes d'une page, du titre jusqu'à ce qui n'est plus la notice : un agenda, un contact, d'autres liens.
    private protected static IReadOnlyList<string> Lines(string title, IElement content)
    {
        var text = new StringBuilder();
        foreach (var node in content.Descendants())
            if (node is IText { ParentElement.LocalName: not ("script" or "style" or "button") } value)
                text.Append(value.Data.Replace('\n', ' '));
            else if (node is IElement { LocalName: "p" or "div" or "br" or "li" or "h1" or "h2" or "h3" or "h4" or "h5" or "td" or "section" or "ul" })
                text.Append('\n');
        var lines = text.ToString().Split('\n').Select(Clean).Where(l => l.Length > 1).ToArray();
        // La notice commence après son intitulé « Biographie », quand il existe.
        var start = Array.FindIndex(lines, l => l.Equals("Biographie", StringComparison.OrdinalIgnoreCase)) + 1;
        return [title, .. lines.Skip(start).TakeWhile(l => !After().IsMatch(l)).Where(l => l != title)];
    }

    private protected static IDocument Parse(string html) => new HtmlParser().ParseDocument(html);

    // Une page entière est une notice. Son titre est le premier hors d'une fenêtre de réglages, sans la fonction que le site y ajoute.
    private protected static Notice OpenPage(string html, Edition edition)
    {
        using var page = Parse(html);
        var title = page.QuerySelectorAll("h1").FirstOrDefault(h => h.Closest("dialog") is null);
        if (title is null || page.QuerySelector("main") is not { } main)
            throw new InvalidDataException($"{edition.Url} n'a plus la forme d'une notice.");
        // Chaque site ajoute une ligne au nom : « 1959 - 1969 » ou « Mandat en cours » avant, « Ministre de l'Essai » après.
        var name = Clean(string.Concat(title.Descendants().OfType<IText>().Where(part => part.ParentElement!.Closest(".pre-title, .fr-text--lead") is null).Select(part => part.Data)));
        var updated = Updated().Match(Clean(main.TextContent));
        return new(edition.ExternalId, edition.Url, name, updated.Success ? Date(updated.Groups["date"].Value)?.Value : null, Lines(name, main));
    }

    [GeneratedRegex(@"(?<!\d)(?:(?:(?<day>\d{1,2})(?:er)?\s+)?(?<month>janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)\s+)?(?<year>(?:18|19|20)\d{2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Dates();

    [GeneratedRegex(@"\bnée?s?\b|\bnaissance\b|\bnaît\b|\bnaquit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Born();

    [GeneratedRegex(@"^\W*(?:\d{1,2}(?:er)?\s+)?(?:\p{L}{3,9}\s+)?\d{4}\W*$")]
    private static partial Regex Lone();

    [GeneratedRegex(@"^(?=.*\d{4})(?:\d|\W|er\b|(?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre|puis|de|du|à|au|et|depuis)\b)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Period();

    [GeneratedRegex(@"\s*\(\s*\d{2} ans\s*\)|,?\s*\bâgée? de \d{2} ans\b,?|,\s*\d{2} ans\s*(?=,)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Age();

    [GeneratedRegex(@"(?<=[.;!?])\s+")]
    private static partial Regex Sentences();

    [GeneratedRegex(@"^(?:agenda\b|à consulter également|contacts?\b|the post\b|partager\b|voir l['’]investiture|l['’]investiture de)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex After();

    // « Mis à jour le 09 décembre 2026 ». L'Élysée écrit « Mis à jour le : », mais ne tient pas cette date à jour : elle n'est pas lue.
    [GeneratedRegex(@"\bMis à jour le (?<date>\d{1,2}(?:er)? \p{L}+ \d{4})")]
    private static partial Regex Updated();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

// L'Élysée : l'équipe du Président et les biographies des présidents de la Ve République.
internal sealed class BiographiesElysee : Biographies
{
    private const string Site = "https://www.elysee.fr", Team = "/la-presidence/cabinet-du-president-de-la-republique-et-services-de-l-elysee";

    internal override string Name => "biographies";
    internal override string License => "Licence ouverte · elysee.fr";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var page = Parse(await client.GetStringAsync($"{Site}/la-presidence/les-presidents-de-la-republique", token));
        // Les présidents sont rangés sous l'intitulé de leur République.
        var presidents = page.QuerySelectorAll("main h2, main h3, main h4, main li a[href]").SkipWhile(e => Clean(e.TextContent) != "Cinquième République").Skip(1)
            .TakeWhile(e => e.LocalName == "a").Select(a => a.GetAttribute("href")!).ToArray();
        return presidents.Length == 0 ? throw new InvalidDataException("La page de l'Élysée ne cite plus les présidents de la Ve République.")
            : [.. presidents.Prepend(Team).Select(path => new RemoteFile(path.Split('/')[^1], Site + path))];
    }

    private protected override IEnumerable<Notice> Open(string content, Edition edition) => [OpenPage(content, edition)];
}

// Le ministère de la Transition écologique : une notice par ministre en fonction.
internal sealed class BiographiesEcologie : Biographies
{
    private const string Site = "https://www.ecologie.gouv.fr";

    internal override string Name => "ecologie-biographies";
    internal override string License => "Licence ouverte 2.0 · ecologie.gouv.fr";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var page = Parse(await client.GetStringAsync($"{Site}/ministres", token));
        var ministers = page.QuerySelectorAll("main .fr-card__title a[href]").Select(a => a.GetAttribute("href")!.Replace(Site, "")).Where(h => h.LastIndexOf('/') == 0).Distinct().ToArray();
        return ministers.Length == 0 ? throw new InvalidDataException("La page des ministres de l'Écologie ne cite plus de notice.")
            : [.. ministers.Select(m => new RemoteFile(m[1..], Site + m))];
    }

    private protected override IEnumerable<Notice> Open(string content, Edition edition) => [OpenPage(content, edition)];
}

// Les ministères économiques : les communiqués qui annoncent une nomination, dans un seul flux.
internal sealed partial class BiographiesBercy : Biographies
{
    internal override string Name => "bercy-biographies";
    internal override string License => "Licence ouverte 2.0 · presse.economie.gouv.fr";

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("nominations", "https://presse.economie.gouv.fr/search/nomination/feed/rss2/")]);

    private protected override IEnumerable<Notice> Open(string content, Edition edition)
    {
        foreach (var item in XDocument.Parse(content).Descendants("item"))
        {
            using var heading = Parse(item.Element("title")?.Value ?? "");
            using var body = Parse(item.Element("{http://purl.org/rss/1.0/modules/content/}encoded")?.Value ?? "");
            var title = Clean(heading.Body!.TextContent);
            if (!Naming().IsMatch(title) || Vacancy().IsMatch(title) || item.Element("link")?.Value is not { } link)
                continue;
            DateOnly? on = DateTimeOffset.TryParse(item.Element("pubDate")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var published) ? DateOnly.FromDateTime(published.Date) : null;
            yield return new(new Uri(link).AbsolutePath.Trim('/'), link, title, on, Lines(title, body.Body!));
        }
    }

    [GeneratedRegex(@"\bnomination\b|\bnommée?s?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Naming();

    // Un poste à pourvoir ou une règle sur les nominations ne nomme personne.
    [GeneratedRegex(@"\bappels? à candidatures?\b|\bnominations équilibrées\b|\bdécret précisant\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Vacancy();
}
