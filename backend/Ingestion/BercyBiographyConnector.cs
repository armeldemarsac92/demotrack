using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed partial class BercyBiographyConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "bercy-biographies";
    internal static readonly Uri Index = new("https://presse.economie.gouv.fr/search/nomination/feed/rss2/");
    internal const string Producer = "Ministères économiques et financiers (presse.economie.gouv.fr)";
    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxItems = 250;
    private const string Office = @"(?<role>direct(?:eur|rice)(?: général(?:e)?(?: adjoint(?:e)?)?)?) (?:de l'|de la |du |des )(?<organization>.+?)";
    private const string NamePart = @"\p{Lu}[\p{L}\p{M}]*(?:[-'][\p{L}\p{M}]+)*";
    private static readonly Organization[] Organizations =
    [
        new("insee", "Institut national de la statistique et des études économiques", "INSEE", "Institut national de la statistique et des études économiques (Insee)"),
        new("tresor", "Direction générale du Trésor", "Trésor"),
        new("dgfip", "Direction générale des Finances publiques", "Finances publiques", "DGFiP"),
        new("daj", "Direction des affaires juridiques des ministères économiques et financiers", "direction des affaires juridiques", "DAJ"),
        new("dgddi", "Direction générale des douanes et droits indirects", "douanes et des droits indirects", "douanes et droits indirects", "DGDDI"),
        new("dgccrf", "Direction générale de la concurrence, de la consommation et de la répression des fraudes", "DGCCRF")
    ];

    public async Task<BiographyCollection> ReadAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("biography.discover");
        activity?.SetTag("source", Source);
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(Index, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != Index ||
            response.Content.Headers.ContentType?.MediaType != "application/rss+xml")
        {
            throw new InvalidDataException("Le flux officiel de Bercy n’a pas été retrouvé.");
        }

        await response.Content.LoadIntoBufferAsync(MaxBytes, timeout.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = MaxBytes
        });
        var root = (await XDocument.LoadAsync(reader, LoadOptions.None, timeout.Token)).Root;
        var channel = root?.Name == "rss" ? root.Element("channel") : null;
        var self = channel?.Elements(Atom + "link").SingleOrDefault(link => (string?)link.Attribute("rel") == "self");
        var items = channel?.Elements("item").ToArray() ?? [];
        if ((string?)self?.Attribute("href") != Index.AbsoluteUri || items.Length is 0 or > MaxItems)
        {
            throw new InvalidDataException("Le flux de nominations de Bercy a un format inattendu.");
        }

        var now = clock.GetUtcNow();
        var profiles = items.Select(item => ReadAppointment(item, now)).OfType<BiographyProfile>().ToArray();
        if (profiles.Length == 0 || profiles.Select(profile => profile.Id).Distinct().Count() != profiles.Length ||
            profiles.Select(profile => PermalinkKey(profile.Document.Url)).Distinct().Count() != profiles.Length)
        {
            throw new InvalidDataException("Le flux de Bercy ne contient pas de nominations distinctes pouvant être vérifiées.");
        }

        activity?.SetTag("biography.notices", profiles.Length);
        return new BiographyCollection(profiles, items.Length);
    }

    internal static string PublicationKey(string externalId) => Digest(externalId);

    internal static string PermalinkKey(string link) => Digest(link.TrimEnd('/') + "/");

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static BiographyProfile? ReadAppointment(XElement item, DateTimeOffset now)
    {
        var categories = item.Elements("category").Select(category => category.Value).ToArray();
        var guid = PostGuid().Match((string?)item.Element("guid") ?? "");
        var link = (string?)item.Element("link") ?? "";
        var title = Normalize(WebUtility.HtmlDecode((string?)item.Element("title") ?? ""));
        var heading = AppointmentHeading().Match(title);
        if (!categories.Contains("Nomination") || !categories.Contains("Communiqué de presse") || !guid.Success ||
            !PostLink().IsMatch(link) || !heading.Success ||
            !DateTimeOffset.TryParse((string?)item.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var publication) ||
            ReadOrganization(heading.Groups["organization"].Value) is not { } organization)
        {
            return null;
        }

        var givenName = heading.Groups["given"].Value;
        var familyName = heading.Groups["family"].Value;
        var role = heading.Groups["role"].Value;
        var content = (string?)item.Element(Content + "encoded") ?? "";
        var clauses = ReadEditorialParagraphs(content).Select(paragraph => OfficialAppointment().Match(paragraph))
            .Where(clause => clause.Success && JorfAppointmentEvidence.SameName(clause.Groups["name"].Value, $"{givenName} {familyName}") &&
                string.Equals(clause.Groups["role"].Value, role, StringComparison.OrdinalIgnoreCase) &&
                ReadOrganization(clause.Groups["organization"].Value) == organization).ToArray();
        if (clauses.Length != 1)
        {
            return null;
        }

        var dateText = clauses[0].Groups["date"].Value.Replace("1er ", "1 ", StringComparison.Ordinal);
        if (!DateOnly.TryParseExact(dateText, "d MMMM yyyy", French, DateTimeStyles.None, out var date) ||
            publication > now)
        {
            return null;
        }

        var startsAt = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var externalId = guid.Groups[1].Value;
        var id = $"bercy-nomination-{externalId}";
        var publishedAt = publication.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var hash = Digest($"{title}\n{link}\n{publishedAt}\n{role}\n{organization.Name}\n{startsAt}");
        var document = new SourceDocument($"{Source}:{id}:{hash}", Producer,
            "Communiqués de nomination", externalId, link, title, now.ToString("O"), publishedAt, externalId, "", hash);
        var position = new BiographyPosition("nomination", organization.Id, organization.Name, "Administration publique", role,
            "public", startsAt, null, "Paragraphe de nomination du communiqué") { Kind = "management" };
        // Keep the publication in the snapshot when an explicit correction defers entry into office.
        var effective = date <= DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Paris).DateTime);
        return new BiographyProfile(id, givenName, familyName, document, null, effective ? [position] : [])
        {
            PlannedPosition = effective ? null : position,
            // The collected source is an RSS item. Its digest is for this XML representation.
            EvidenceSha256 = Digest(item.ToString(SaveOptions.DisableFormatting))
        };
    }

    private static Organization? ReadOrganization(string value) => Organizations.FirstOrDefault(organization =>
        string.Equals(value, organization.Name, StringComparison.OrdinalIgnoreCase) ||
        organization.Aliases.Contains(value, StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> ReadEditorialParagraphs(string content)
    {
        using var document = new HtmlParser().ParseDocument(content);
        if (document.QuerySelector("style, link[rel~=stylesheet]") is not null)
        {
            return [];
        }

        // The feed publishes plain editorial paragraphs with typographic spans and emphasis.
        // A paragraph with another kind of child is skipped as a whole to avoid joining clauses across removals.
        return document.QuerySelectorAll("p").Where(paragraph =>
            paragraph.Closest("[id], [class], [hidden], [aria-hidden], [inert], :not(html, body, div, p)") is null)
            .Where(paragraph =>
                !paragraph.QuerySelectorAll("*").Any(child => child.LocalName is not ("span" or "strong" or "em" or "b" or "i")))
            .Where(paragraph => !paragraph.QuerySelectorAll("*").Any(child => child.Matches("[id], [class], [hidden], [aria-hidden], [inert]")))
            .Where(paragraph => AncestorsAndSelf(paragraph).Concat(paragraph.QuerySelectorAll("[style]"))
                .SelectMany(element => (element.GetAttribute("style") ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .All(declaration => TypographicStyle().IsMatch(declaration)))
            .Select(paragraph => Normalize(paragraph.TextContent)).ToArray();
    }

    private static IEnumerable<AngleSharp.Dom.IElement> AncestorsAndSelf(AngleSharp.Dom.IElement element)
    {
        for (var current = element; current is not null; current = current.ParentElement)
        {
            yield return current;
        }
    }

    private static string Normalize(string value) => Whitespace().Replace(
        value.Replace('’', '\'').Normalize(NormalizationForm.FormC), " ").Trim();

    [GeneratedRegex(@"\Ahttps://presse\.economie\.gouv\.fr/\?p=([1-9][0-9]{0,9})\z", RegexOptions.CultureInvariant)]
    private static partial Regex PostGuid();

    [GeneratedRegex(@"\Ahttps://presse\.economie\.gouv\.fr/[a-z0-9][a-z0-9-]{0,250}/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PostLink();

    [GeneratedRegex(@"\ANomination de (?<given>" + NamePart + ") (?<family>" + NamePart + ") au poste de " + Office + @"\z",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AppointmentHeading();

    [GeneratedRegex(@"\A(?:Sur proposition de [^.]+, )?(?<name>" + NamePart + " " + NamePart +
        @") (?:est nommé(?:e)?|a été nommé(?:e)?) " + Office +
        @"(?: en Conseil des ministres du [0-9]{1,2}(?:er)? \p{L}+(?: [0-9]{4})?)?" +
        @"(?:(?: à compter du |\. (?:Il|Elle) prendra ses fonctions le )(?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})(?=[.,]|\z)|(?=\.|\z))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex OfficialAppointment();

    [GeneratedRegex(@"\A(?:font-family\s*:[ \p{L},'""-]+|font-size\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?(?:px|pt|em|rem)|" +
        @"line-height\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?%?|text-align\s*:\s*(?:left|right|center|justify)|" +
        @"(?:margin|padding)(?:-(?:block-start|block-end|top|bottom|left|right))?\s*:\s*[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TypographicStyle();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();

    private sealed record Organization(string Id, string Name, params string[] Aliases);
}
