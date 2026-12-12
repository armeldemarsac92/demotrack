using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class EcologieBiographyConnector(
    IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "ecologie-biographies";
    internal static readonly Uri Index = new("https://www.ecologie.gouv.fr/ministres");
    private const int MaxNotices = 20;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const int MaxCareerItems = 40;
    internal const string License = "Licence ouverte Etalab 2.0";
    internal const string Producer = "Ministères de la Transition écologique et de l’Aménagement du territoire (ecologie.gouv.fr)";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    internal async Task<(IReadOnlyList<Notice> Notices, int Received, string IndexSha256, string[] Gone)> CaptureAsync(
        CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        Page index;
        MinisterLink[] links;
        using (var activity = Telemetry.Activities.StartActivity("biography.discover"))
        {
            index = await ReadPageAsync(client, Index, cancellationToken)
                ?? throw new InvalidDataException("L’index des ministres n’est plus publié.");
            links = ReadIndex(index.Content);
            activity?.SetTag("source", Source);
            activity?.SetTag("biography.notices", links.Length);
        }
        var notices = new List<Notice>(links.Length);
        var gone = new List<string>();
        foreach (var link in links)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellationToken);
            var page = await ReadPageAsync(client, link.Url, cancellationToken);
            if (page is null)
                gone.Add(link.Url.AbsoluteUri);
            else
            {
                var (section, items) = ReadCareer(link, page);
                notices.Add(CaptureNotice(link, page, section, items));
            }
        }

        return (notices, links.Length, index.Hash, gone.Order(StringComparer.Ordinal).ToArray());
    }

    private static MinisterLink[] ReadIndex(string main)
    {
        if (Text(PageTitle().Match(main).Groups[1].Value) != "Ministres")
        {
            throw new InvalidDataException("L’index des ministres n’a pas été retrouvé.");
        }

        var cards = MinisterCards().Matches(main);
        if (cards.Count is 0 or > MaxNotices)
        {
            throw new InvalidDataException("L’index des ministres ne contient pas un nombre valide de notices.");
        }

        var links = cards.Select(card =>
        {
            var link = CardLink().Match(card.Groups[1].Value);
            var href = WebUtility.HtmlDecode(link.Groups[1].Value);
            var name = Text(link.Groups[2].Value);
            if (!NoticePath().IsMatch(href) || !PersonName().IsMatch(name))
            {
                throw new InvalidDataException("L’index des ministres contient un lien de notice invalide.");
            }
            return new MinisterLink(new Uri(Index, href), name);
        }).ToArray();
        if (links.Select(link => link.Url).Distinct().Count() != links.Length)
        {
            throw new InvalidDataException("L’index des ministres contient des liens de notices en double.");
        }

        return links;
    }

    private static (string Section, string[] Items) ReadCareer(MinisterLink link, Page page)
    {
        if (!MinisterPage().IsMatch(page.Content) || Text(PageTitle().Match(page.Content).Groups[1].Value) != link.Name)
        {
            throw new InvalidDataException("L’identité de la notice du ministère n’a pas été retrouvée.");
        }

        var career = CareerList().Matches(page.Content);
        if (career.Count != 1)
        {
            throw new InvalidDataException("La section professionnelle de la notice n’a pas été retrouvée.");
        }

        var items = ListItems().Matches(career[0].Groups[3].Value);
        if (items.Count is 0 or > MaxCareerItems)
        {
            throw new InvalidDataException("La liste professionnelle de la notice est invalide.");
        }

        var section = Text(career[0].Groups[2].Value);
        return (section, items.Select(item => Text(item.Groups[1].Value)).ToArray());
    }

    private Notice CaptureNotice(MinisterLink link, Page page, string section, IReadOnlyList<string> items)
    {
        var updatedAt = ReadEditorialDate(page.Content, "Mis à jour le ");
        var publishedAt = ReadEditorialDate(page.Content, "Publié le ");
        if (updatedAt is null && publishedAt is null)
        {
            throw new InvalidDataException("La date éditoriale de la notice n’a pas été retrouvée.");
        }
        var slug = link.Url.AbsolutePath[1..];
        var id = $"ecologie-{slug}";
        var document = new SourceDocument($"{Source}:{id}:{page.Hash}",
            Producer,
            "Notices biographiques des ministres", slug, link.Url.AbsoluteUri, link.Name, clock.GetUtcNow().ToString("O"),
            publishedAt, slug, License, page.Hash);
        var space = link.Name.IndexOf(' ');
        return new Notice(id, link.Name[..space], link.Name[(space + 1)..], document, updatedAt, section, items);
    }

    private static async Task<Page?> ReadPageAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri != url)
        {
            throw new InvalidDataException("Le ministère n’a pas répondu directement à l’URL officielle.");
        }
        if (url != Index && response.StatusCode == HttpStatusCode.Gone)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "text/html")
        {
            throw new InvalidDataException("Le ministère n’a pas renvoyé une page HTML complète.");
        }

        await response.Content.LoadIntoBufferAsync(MaxPageBytes, timeout.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var html = await response.Content.ReadAsStringAsync(timeout.Token);
        var main = MainContent().Match(NonContent().Replace(html, ""));
        if (!main.Success)
        {
            throw new InvalidDataException("La page du ministère ne contient pas de contenu principal.");
        }
        return new Page(main.Groups[1].Value, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static string? ReadEditorialDate(string main, string prefix)
    {
        var matches = Paragraphs().Matches(main).Select(match => Text(match.Groups[1].Value))
            .Where(text => text.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0)
        {
            return null;
        }
        if (matches.Length != 1 || !DateOnly.TryParseExact(matches[0][prefix.Length..],
            ["d MMMM yyyy", "dd MMMM yyyy", "yyyy, d MMMM", "yyyy, dd MMMM"], French, DateTimeStyles.None, out var date))
        {
            throw new InvalidDataException("Une date éditoriale de la notice du ministère est invalide.");
        }
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string Fingerprint(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string OrganizationId(string name, string type)
    {
        var normalizedName = CompareText(name).ToLowerInvariant();
        return type == "Entreprise" ? "entreprise-" + Fingerprint(normalizedName)[..24]
            : "organisme-" + Fingerprint($"{type}|{normalizedName}")[..24];
    }

    internal static (string Id, string GroupId, string LegacyId) RoleIds(string organizationId, string title, string? start, string? end)
    {
        var groupId = Fingerprint($"{organizationId}|{CompareText(title).ToLowerInvariant()}")[..32];
        return (Fingerprint($"{groupId}|term|{start}|{end}")[..32], groupId, LegacyStartId(organizationId, title, start));
    }

    internal static ILookup<string, (string Name, string Locator)> DocumentedAcronyms(
        IEnumerable<(string Label, string Locator)> observations) =>
        observations.Select(observation => (Label: BiographyOrganizationLabels.ReadExplicitAcronym(observation.Label), observation.Locator))
            .Where(item => item.Label is not null)
            .DistinctBy(item => (item.Label!.Value.Acronym, CompareText(item.Label.Value.Name).ToUpperInvariant()))
            .ToLookup(item => item.Label!.Value.Acronym, item => (item.Label!.Value.Name, item.Locator), StringComparer.Ordinal);

    internal static IEnumerable<BiographyPosition> ConsolidateDocumentedRoles(IEnumerable<BiographyPosition> positions)
    {
        foreach (var group in positions.GroupBy(position => position.Id, StringComparer.Ordinal))
        {
            var first = group.First();
            var spelling = group.FirstOrDefault(position => position.OrganizationAcronym is not null);
            yield return first with
            {
                Locator = string.Join('\n', group.Select(position => position.Locator).Distinct(StringComparer.Ordinal)),
                OrganizationAcronym = spelling?.OrganizationAcronym,
                OrganizationAcronymLocator = spelling?.OrganizationAcronymLocator
            };
        }
    }

    internal static IEnumerable<string> LegacyPeriodIds(BiographyPosition position, string? start, string? end)
    {
        yield return position.GroupId!;
        yield return LegacyStartId(position.OrganizationId, position.Title, start);
        foreach (var precision in new[] { 4, 7, 10 })
        {
            yield return Fingerprint($"{position.GroupId}|{DatePrefix(start, precision)}|{DatePrefix(end, precision)}")[..32];
        }
    }

    private static string LegacyStartId(string organizationId, string title, string? start) =>
        Fingerprint($"{organizationId}|{CompareText(title).ToLowerInvariant()}|{start}")[..32];

    private static string? DatePrefix(string? date, int precision) =>
        date is null ? null : date[..Math.Min(precision, date.Length)];

    private static string CompareText(string value) => value.Replace('’', '\'');

    private static string Text(string html) => Whitespace().Replace(
        WebUtility.HtmlDecode(Tags().Replace(html, "")).Normalize(NormalizationForm.FormC), " ").Trim();

    internal sealed record Notice(string Id, string GivenName, string FamilyName, SourceDocument Document,
        string? UpdatedAt, string Section, IReadOnlyList<string> CareerItems);

    private sealed record Page(string Content, string Hash);
    private sealed record MinisterLink(Uri Url, string Name);

    [GeneratedRegex(@"<!--[\s\S]*?-->|<(script|style|template|dialog)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<main\b[^>]*>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"<h1\b[^>]*>\s*<span\b[^>]*>([\s\S]*?)</span\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex PageTitle();

    [GeneratedRegex("""<h3\b[^>]*\sclass\s*=\s*(?<quote>["'])(?:[^"']*\s)?fr-card__title(?:\s[^"']*)?\k<quote>[^>]*>([\s\S]*?)</h3\s*>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MinisterCards();

    [GeneratedRegex("""\A\s*<a\b[^>]*\shref="([^"]+)"[^>]*>([\s\S]*?)</a\s*>\s*\z""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CardLink();

    [GeneratedRegex(@"\A/[a-z]+(?:-[a-z]+)+\z", RegexOptions.None, 1000)]
    private static partial Regex NoticePath();

    [GeneratedRegex(@"\A[\p{L}’'\-]+(?: [\p{L}’'\-]+)+\z", RegexOptions.None, 1000)]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\bnode--type-minister\b", RegexOptions.None, 1000)]
    private static partial Regex MinisterPage();

    [GeneratedRegex(@"<(h[2-4])\b[^>]*>(\s*(?:<span\b[^>]*>\s*)?Parcours professionn?el\s*(?:</span\s*>)?\s*)</\1\s*>\s*<ul\b[^>]*>([\s\S]*?)</ul\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CareerList();

    [GeneratedRegex(@"<li\b[^>]*>((?:(?!</?li\b)[\s\S])*)</li\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ListItems();

    [GeneratedRegex(@"<p\b[^>]*>((?:(?!</?p\b)[\s\S])*)</p\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Paragraphs();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}
