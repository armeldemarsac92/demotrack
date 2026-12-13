using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed partial class BercyBiographyConnector(IHttpClientFactory clients)
{
    public const string Source = "bercy-biographies";
    internal static readonly Uri Index = new("https://presse.economie.gouv.fr/search/nomination/feed/rss2/");
    internal const string Producer = "Ministères économiques et financiers (presse.economie.gouv.fr)";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxItems = 250;

    internal sealed record Publication(string ExternalId, string Url, string Title, DateTimeOffset PublishedAt,
        string Sha256, IReadOnlyList<Paragraph> Paragraphs);

    internal sealed record Paragraph(int Number, string Text);

    internal async Task<(IReadOnlyList<Publication> Publications, int Received)> CaptureAsync(CancellationToken token)
    {
        var items = await ReadItemsAsync(token);
        return (items.Select(ReadPublication).OfType<Publication>().ToArray(), items.Length);
    }

    private async Task<XElement[]> ReadItemsAsync(CancellationToken token)
    {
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

        return items;
    }

    internal static string PublicationKey(string externalId) => Digest(externalId);

    internal static string PermalinkKey(string link) => Digest(link.TrimEnd('/') + "/");

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Publication? ReadPublication(XElement item)
    {
        var title = Normalize(WebUtility.HtmlDecode((string?)item.Element("title") ?? ""));
        var categories = item.Elements("category").Select(category => category.Value).ToArray();
        var guid = PostGuid().Match((string?)item.Element("guid") ?? "");
        var link = (string?)item.Element("link") ?? "";
        if (!categories.Contains("Nomination") || !categories.Contains("Communiqué de presse") || !guid.Success ||
            !PostLink().IsMatch(link) ||
            !DateTimeOffset.TryParse((string?)item.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var publication))
        {
            return null;
        }

        var content = (string?)item.Element(Content + "encoded") ?? "";
        // The feed item digest covers its XML representation.
        return new Publication(guid.Groups[1].Value, link, title, publication,
            Digest(item.ToString(SaveOptions.DisableFormatting)), ReadEditorialParagraphs(content));
    }

    private static IReadOnlyList<Paragraph> ReadEditorialParagraphs(string content)
    {
        using var document = new HtmlParser().ParseDocument(content);
        if (document.QuerySelector("style, link[rel~=stylesheet]") is not null)
        {
            return [];
        }

        var paragraphs = document.QuerySelectorAll("p");
        var editorial = new List<Paragraph>();
        for (var index = 0; index < paragraphs.Length; index++)
        {
            var paragraph = paragraphs[index];
            if (paragraph.Closest("[id], [class], [hidden], [aria-hidden], [inert], :not(html, body, div, p)") is null
                && paragraph.QuerySelectorAll("*").All(child =>
                    child.LocalName is "span" or "strong" or "em" or "b" or "i" or "sup" or "u" or "br" or "img" or "a")
                && !paragraph.QuerySelectorAll("*").Any(child => child.Matches("[id], [class], [hidden], [aria-hidden], [inert]"))
                && AncestorsAndSelf(paragraph).Concat(paragraph.QuerySelectorAll("[style]"))
                    .SelectMany(element => (element.GetAttribute("style") ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    .All(declaration => TypographicStyle().IsMatch(declaration) || MarginShorthand().IsMatch(declaration)))
            {
                // A marker unavailable in RSS XML keeps the plain text on either side separate.
                foreach (var boundary in paragraph.QuerySelectorAll("br, img, a"))
                    boundary.Parent?.ReplaceChild(document.CreateTextNode("\0"), boundary);

                var text = string.Join('\n', paragraph.TextContent.Split('\0')
                    .Select(Normalize).Where(segment => segment.Length != 0));
                editorial.Add(new Paragraph(index + 1, text));
            }
        }

        return editorial;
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

    [GeneratedRegex(@"\A(?:font-family\s*:[ \p{L},'""-]+|font-size\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?(?:px|pt|em|rem)|" +
        @"line-height\s*:\s*[1-9][0-9]?(?:\.[0-9]+)?%?|text-align\s*:\s*(?:left|right|center|justify)|" +
        @"(?:margin|padding)(?:-(?:block-start|block-end|top|bottom|left|right))?\s*:\s*[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TypographicStyle();

    [GeneratedRegex(@"\Amargin\s*:\s*[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?(?:\s+[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?){1,3}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MarginShorthand();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}
