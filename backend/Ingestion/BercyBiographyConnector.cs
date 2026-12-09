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
    private const string Office = @"(?<role>direct(?:eur|rice)(?: général(?:e)?(?: adjoint(?:e)?)?)?) (?:de l'|de la |du |des |de |d')(?<organization>.+?)";
    private const string NamePart = @"\p{Lu}[\p{L}\p{M}]*(?:[-'][\p{L}\p{M}]+)*";
    private const string LabelWord = @"[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*";
    private static readonly char[] LabelSeparators = [' ', ',', '\'', '-', '‐', '‑', '&'];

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
            !DateTimeOffset.TryParse((string?)item.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var publication))
        {
            return null;
        }

        var givenName = heading.Groups["given"].Value;
        var familyName = heading.Groups["family"].Value;
        var role = heading.Groups["role"].Value;
        var content = (string?)item.Element(Content + "encoded") ?? "";
        var paragraphs = ReadEditorialParagraphs(content).ToArray();
        var clauses = paragraphs.SelectMany(paragraph => OfficialAppointment().Matches(paragraph))
            .Where(clause => clause.Success && JorfAppointmentEvidence.SameName(clause.Groups["name"].Value, $"{givenName} {familyName}") &&
                string.Equals(clause.Groups["role"].Value, role, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (clauses.Length != 1 || ReadOrganization(heading.Groups["organization"].Value,
            clauses[0].Groups["organization"].Value) is not { } designation)
        {
            return null;
        }

        var organization = DocumentedEmployer().IsMatch(designation) ? designation : ReadAdministrativeDesignation(designation, paragraphs);
        if (organization is null)
            return null;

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
        var hash = Digest($"{title}\n{link}\n{publishedAt}\n{role}\n{organization}\n{startsAt}");
        var document = new SourceDocument($"{Source}:{id}:{hash}", Producer,
            "Communiqués de nomination", externalId, link, title, now.ToString("O"), publishedAt, externalId, "", hash);
        var organizationId = Digest(organization.ToUpperInvariant());
        var publicEmployer = PublicOrganizationLabel().IsMatch(organization);
        var locator = organization == designation ? "Paragraphe de nomination du communiqué"
            : "Paragraphe de nomination et désignation administrative du communiqué";
        var position = new BiographyPosition("nomination", organizationId, organization,
            publicEmployer ? "Organisme public" : "Organisme", role, publicEmployer ? "public" : "unknown",
            startsAt, null, locator) { Kind = "management", OrganizationDesignation = designation };
        // Keep the publication in the snapshot when an explicit correction defers entry into office.
        var effective = date <= DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Paris).DateTime);
        return new BiographyProfile(id, givenName, familyName, document, null, effective ? [position] : [])
        {
            PlannedPosition = effective ? null : position,
            // The collected source is an RSS item. Its digest is for this XML representation.
            EvidenceSha256 = Digest(item.ToString(SaveOptions.DisableFormatting))
        };
    }

    private static string? ReadOrganization(string heading, string clause)
    {
        var titleLabel = ReadLabel(heading);
        var appointmentLabel = ReadLabel(clause);
        if (titleLabel is not { } announced || appointmentLabel is not { } appointed)
            return null;

        if (string.Equals(announced.Name, appointed.Name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(announced.Name, appointed.Abbreviation, StringComparison.OrdinalIgnoreCase))
            return appointed.Name;

        return string.Equals(announced.Abbreviation, appointed.Name, StringComparison.OrdinalIgnoreCase)
            ? announced.Name : null;
    }

    private static string? ReadAdministrativeDesignation(string label, string[] paragraphs)
    {
        var shortLabel = CoordinatedArticle().Replace(label, " et ");
        return paragraphs.SelectMany(paragraph => AdministrativeDesignation().Matches(paragraph))
            .FirstOrDefault(match => string.Equals(CoordinatedArticle().Replace(match.Groups["label"].Value.Trim(), " et "),
                shortLabel, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
    }

    private static (string Name, string? Abbreviation)? ReadLabel(string value)
    {
        if (value.Length is < 2 or > 180 || AmbiguousOrganizationLabel().IsMatch(value))
            return null;

        var label = OrganizationLabel().Match(value);
        if (!label.Success)
            return null;

        var name = label.Groups["name"].Value;
        var abbreviation = label.Groups["abbreviation"];
        if (!abbreviation.Success)
            return (name, null);

        // The notice must associate the initials with the full label. A parenthesis can also indicate a place.
        var initials = string.Concat(name.Split(LabelSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.ToLowerInvariant() is not ("à" or "au" or "aux" or "d" or "de" or "des" or "du" or "en" or "et" or "l" or "la" or "le" or "les"))
            .Select(word => word.Normalize(NormalizationForm.FormD)[0]));
        return string.Equals(abbreviation.Value, initials, StringComparison.OrdinalIgnoreCase)
            ? (name, abbreviation.Value) : null;
    }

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
                !paragraph.QuerySelectorAll("*").Any(child => child.LocalName is not ("span" or "strong" or "em" or "b" or "i" or "sup")))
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

    [GeneratedRegex(@"(?:\A|(?<=\. ))(?:Sur proposition de [^.]+, )?(?<name>" + NamePart + " " + NamePart +
        @") (?:est nommé(?:e)?|a été nommé(?:e)?) " + Office +
        @"(?: en Conseil des ministres du [0-9]{1,2}(?:er)? \p{L}+(?: [0-9]{4})?)?" +
        @"(?:(?: à compter du |\. (?:Il|Elle) prendra ses fonctions le )(?<date>[0-9]{1,2}(?:er)? \p{L}+ [0-9]{4})(?=[.,]|\z)|(?=\.|\z))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex OfficialAppointment();

    [GeneratedRegex(@"\A(?<name>" + LabelWord + @"(?:(?:['‐‑-]|, | & | )" + LabelWord + @")*)(?: \((?<abbreviation>\p{L}{2,12})\))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OrganizationLabel();

    [GeneratedRegex(@"\A(?:(?i:agence|association|atelier|direction générale|établissement|fondation|fonds|groupe|institut|ministère|service de l'État|administration centrale de l'État) .+|\p{Lu}[\p{L}\p{M}'-]* \p{Lu}.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DocumentedEmployer();

    [GeneratedRegex(@"\bdirection générale (?:de l'|du |des |de la |de )(?<label>[^,.;:()]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex AdministrativeDesignation();

    [GeneratedRegex(" et (?:de l'|de la |du |des )", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CoordinatedArticle();

    [GeneratedRegex(@"\A(?:ministère|établissement public|service de l'État|administration centrale de l'État) ",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex PublicOrganizationLabel();

    [GeneratedRegex(@"\bou\b|\bet (?:de l'|du |de la |des )?(?:direction|institut|ministère|association|agence|établissement|société)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex AmbiguousOrganizationLabel();

    [GeneratedRegex(@"\A(?:font-family\s*:[ \p{L},'""-]+|font-size\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?(?:px|pt|em|rem)|" +
        @"line-height\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?%?|text-align\s*:\s*(?:left|right|center|justify)|" +
        @"(?:margin|padding)(?:-(?:block-start|block-end|top|bottom|left|right))?\s*:\s*[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TypographicStyle();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}
