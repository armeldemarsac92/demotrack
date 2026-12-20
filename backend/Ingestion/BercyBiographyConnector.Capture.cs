using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed partial class BercyBiographyConnector
{
    internal static Uri Feed => Index;
    internal const string Producer = "Ministères économiques et financiers (presse.economie.gouv.fr)";
    internal sealed record Publication(string ExternalId, string Url, string Title, DateTimeOffset PublishedAt,
        string Sha256, IReadOnlyList<Paragraph> Paragraphs);

    internal sealed record Paragraph(int Number, string Text);

    internal async Task<(IReadOnlyList<Publication> Publications, int Received)> CaptureAsync(CancellationToken token)
    {
        var items = await ReadItemsAsync(token);
        var publications = items.Where(item => item.Elements("category").Any(c => c.Value == "Nomination") &&
            item.Elements("category").Any(c => c.Value == "Communiqué de presse"))
            .Select(item => ReadPublication(item) ?? throw new InvalidDataException("Un communiqué de nomination est incomplet.")).ToArray();
        if (publications.Length == 0 || publications.Any(p => p.PublishedAt > clock.GetUtcNow()) ||
            publications.Select(p => p.ExternalId).Distinct(StringComparer.Ordinal).Count() != publications.Length ||
            publications.Select(p => PermalinkKey(p.Url)).Distinct(StringComparer.Ordinal).Count() != publications.Length)
            throw new InvalidDataException("Le flux de nominations contient des identifiants ambigus.");
        return (publications, items.Length);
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
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxBytes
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
    private static Publication? ReadPublication(XElement item)
    {
        var title = Normalize(WebUtility.HtmlDecode((string?)item.Element("title") ?? ""));
        var categories = item.Elements("category").Select(category => category.Value).ToArray();
        var guid = PostGuid().Match((string?)item.Element("guid") ?? "");
        var link = (string?)item.Element("link") ?? "";
        if (!categories.Contains("Nomination") || !categories.Contains("Communiqué de presse") || !guid.Success ||
            !PostLink().IsMatch(link) || string.IsNullOrWhiteSpace(title) ||
            !DateTimeOffset.TryParse((string?)item.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var publication))
        {
            return null;
        }

        var content = (string?)item.Element(Content + "encoded") ?? "";
        // The feed item digest covers its XML representation.
        return new Publication(guid.Groups[1].Value, link, title, publication,
            Digest(item.ToString(SaveOptions.DisableFormatting)), ReadCapturedParagraphs(content));
    }

    private static IReadOnlyList<Paragraph> ReadCapturedParagraphs(string content)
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

    [GeneratedRegex(@"\Amargin\s*:\s*[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?(?:\s+[0-9]{1,2}(?:\.[0-9]+)?(?:px|pt|cm|em|rem)?){1,3}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MarginShorthand();

}
