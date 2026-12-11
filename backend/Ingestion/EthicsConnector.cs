using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record EthicsOpinion(string Id, string Number, string OpinionDate, string Category, string? Outcome,
    SourceDocument Document, string Locator, string ReferenceUrl, string? NominalSubjectName = null,
    string? PublicationFormat = null);

internal sealed partial class EthicsConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "ethics";
    public const string CatalogueUrl = "https://www.hatvp.fr/consulter-les-deliberations-et-avis/";
    public const string TermsUrl = "https://www.hatvp.fr/mentions-legales/";
    internal const string InExtensoFormat = "in_extenso";
    internal const string SummaryFormat = "summary";
    private const int MaxCatalogueBytes = 2 * 1024 * 1024;
    private const int MaxNamePartLength = 100;
    private const string FamilyNamePart = @"(?:(?:d|de|du|des|la|le|van|von) |[dl][’'])*\p{Lu}[\p{L}\p{M}]*";
    private static readonly string[] CompactHeadings =
        ["Date", "N° de délibération", "Type de document", "Mots-clés", "Sens de l'avis"];
    private static readonly int[] CompactGroupWidths = [2, 1, 1, 1];
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    public async Task<IReadOnlyList<EthicsOpinion>> ReadAsync(CancellationToken cancellationToken)
    {
        var collectedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Source);
        byte[] payload;
        string html;
        using (var download = Telemetry.Activities.StartActivity("ingestion.download"))
        {
            download?.SetTag("source", Source);
            using var response = await client.GetAsync(CatalogueUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != new Uri(CatalogueUrl) ||
                response.Content.Headers.ContentType?.MediaType != "text/html")
            {
                throw new InvalidDataException("La HATVP n’a pas renvoyé directement le catalogue HTML des avis.");
            }

            await response.Content.LoadIntoBufferAsync(MaxCatalogueBytes, timeout.Token);
            payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            html = await response.Content.ReadAsStringAsync(timeout.Token);
            Telemetry.DownloadBytes.Add(payload.Length, SourceTag);
        }

        using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
        parse?.SetTag("source", Source);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var document = new SourceDocument($"{Source}:catalogue:{hash}", "Haute Autorité pour la transparence de la vie publique",
            "Délibérations et avis", "table-deliberations", CatalogueUrl, "Catalogue des délibérations et avis",
            collectedAt.ToString("O"), null, "consulter-les-deliberations-et-avis",
            $"© Haute Autorité pour la transparence de la vie publique, droits de reproduction réservés ({TermsUrl})", hash);
        return ReadOpinions(html, document, timeout.Token);
    }

    private static EthicsOpinion[] ReadOpinions(string html, SourceDocument document, CancellationToken cancellationToken)
    {
        using var page = new HtmlParser().ParseDocument(html);
        var table = page.QuerySelector("table#table-deliberations");
        var headerRows = table?.QuerySelectorAll(":scope > thead > tr");
        var headerCells = headerRows?.Length == 1 ? headerRows[0].Children : null;
        var compact = headerCells?.Length == 2;
        var headingCells = compact ? ReadCompactColumns(headerCells!, "th") : ReadDesktopColumns(headerCells, "th");
        var headings = headingCells?.Select(cell => Normalize(cell.TextContent)).ToArray() ?? [];
        var numberColumn = Array.IndexOf(headings, "N° de délibération");
        var dateColumn = Array.IndexOf(headings, "Date");
        var categoryColumn = Array.IndexOf(headings, "Type de document");
        var outcomeColumn = Array.IndexOf(headings, "Sens de l'avis");
        var keywordsColumn = Array.IndexOf(headings, "Mots-clés");
        if (table is null || headings.Length != 5 || numberColumn < 0 || dateColumn < 0 ||
            categoryColumn < 0 || outcomeColumn < 0 || (compact && !headings.SequenceEqual(CompactHeadings)))
        {
            throw new InvalidDataException("Le tableau des délibérations et avis HATVP est absent ou son schéma a changé.");
        }

        var opinions = new Dictionary<string, EthicsOpinion>(StringComparer.Ordinal);
        foreach (var row in table.QuerySelectorAll(":scope > tbody > tr"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var columns = compact ? ReadCompactColumns(row.Children, "td") : ReadDesktopColumns(row.Children, "td");
            if (columns is null)
            {
                throw new InvalidDataException("Une ligne du tableau HATVP ne correspond pas au schéma attendu.");
            }

            var category = Normalize(columns[categoryColumn].TextContent);
            var mobility = category is "Reconversion professionnelle (agent)" or "Reconversion professionnelle (resp.)"
                or "Création / reprise d'entreprise";
            if (!mobility && category is not ("Prénomination" or "Avis sur une question déontologique"))
            {
                continue;
            }

            var deliberation = columns[numberColumn];
            var links = deliberation.QuerySelectorAll("a[href]");
            var link = links.FirstOrDefault();
            var number = Normalize(link?.TextContent ?? "");
            var outcome = Normalize(columns[outcomeColumn].TextContent);
            if (!Number().IsMatch(number) ||
                !DateOnly.TryParseExact(Normalize(columns[dateColumn].TextContent), "yyyy/MM/dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                !Uri.TryCreate(link?.GetAttribute("href"), UriKind.Absolute, out var reference) ||
                reference is not { Scheme: "https", IsDefaultPort: true, Host: "www.hatvp.fr", UserInfo.Length: 0,
                    Query.Length: 0, Fragment.Length: 0 } ||
                !reference.AbsolutePath.StartsWith("/wordpress/wp-content/uploads/", StringComparison.Ordinal) ||
                !reference.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Le catalogue peut réutiliser un numéro pour des avis distincts ou publier plusieurs formats.
            var referenceUrl = reference.AbsoluteUri;
            var dateValue = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var referenceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(referenceUrl)));
            var id = $"{Source}:{number}:{referenceHash}";
            var publicationFormat = links.Length == 1 ? ReadPublicationFormat(deliberation) : null;
            var nominalSubjectName = mobility && keywordsColumn >= 0 && publicationFormat == InExtensoFormat
                ? ReadNominalSubjectName(columns[keywordsColumn])
                : null;
            var opinion = new EthicsOpinion(id, number, dateValue, category, outcome.Length == 0 ? null : outcome,
                document, $"Tableau des délibérations et avis, référence {number} du {dateValue}", referenceUrl,
                nominalSubjectName, publicationFormat);
            if (!opinions.TryAdd(id, opinion))
            {
                var existing = opinions[id];
                if (existing with { NominalSubjectName = null, PublicationFormat = null } !=
                    opinion with { NominalSubjectName = null, PublicationFormat = null })
                {
                    throw new InvalidDataException($"Le catalogue HATVP contient des métadonnées divergentes pour la référence {number}.");
                }

                opinions[id] = existing with
                {
                    NominalSubjectName = existing.NominalSubjectName == nominalSubjectName ? nominalSubjectName : null,
                    PublicationFormat = existing.PublicationFormat == publicationFormat ? publicationFormat : null
                };
            }
        }

        if (opinions.Count == 0)
        {
            throw new InvalidDataException("Le catalogue HATVP ne contient aucun avis déontologique exploitable.");
        }

        return opinions.Values.ToArray();
    }

    private static IElement[]? ReadDesktopColumns(IHtmlCollection<IElement>? cells, string tagName) =>
        cells?.Length == 5 && cells.All(cell => cell.LocalName == tagName) ? cells.ToArray() : null;

    private static IElement[]? ReadCompactColumns(IHtmlCollection<IElement> cells, string tagName)
    {
        if (cells.Length != 2 || cells.Any(cell => cell.LocalName != tagName) ||
            cells[1].ChildElementCount != 0 || !string.IsNullOrWhiteSpace(cells[1].TextContent) ||
            !string.Equals(Whitespace().Replace(cells[1].GetAttribute("style") ?? "", "").TrimEnd(';'),
                "display:none", StringComparison.OrdinalIgnoreCase) ||
            cells[0].ChildNodes.OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)))
        {
            return null;
        }

        var groups = cells[0].Children.Where(element => element.LocalName != "br").ToArray();
        if (groups.Length != CompactGroupWidths.Length)
            return null;

        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (group.LocalName != "div" || !group.ClassList.Contains("row") ||
                group.Children.Length != CompactGroupWidths[index] ||
                group.Children.Any(column => column.LocalName != "div" || !column.ClassList.Contains("col")) ||
                group.ChildNodes.OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)))
            {
                return null;
            }
        }

        return groups.SelectMany(group => group.Children).ToArray();
    }

    private static string? ReadPublicationFormat(IElement deliberation)
    {
        var formats = deliberation.QuerySelectorAll(".formatDelib");
        if (formats.Length != 1)
            return null;

        return Normalize(formats[0].TextContent) switch
        {
            "(in extenso)" => InExtensoFormat,
            "(résumé)" => SummaryFormat,
            _ => null
        };
    }

    private static string? ReadNominalSubjectName(IElement keywords)
    {
        var markers = keywords.QuerySelectorAll(":scope > span.uppercase");
        if (markers.Length != 1 || keywords.ChildElementCount != 1 || markers[0].ChildElementCount != 0)
        {
            return null;
        }

        var marker = markers[0];
        var familyText = marker.TextContent;
        var givenText = string.Concat(keywords.ChildNodes.SkipWhile(node => node != marker)
            .Skip(1).OfType<IText>().Select(text => text.TextContent));
        if (familyText.Length > MaxNamePartLength || givenText.Length is 0 or > MaxNamePartLength ||
            !char.IsWhiteSpace(givenText[0]) ||
            keywords.ChildNodes.TakeWhile(node => node != marker).OfType<IText>()
                .Any(text => !string.IsNullOrWhiteSpace(text.TextContent)))
        {
            return null;
        }

        var family = Normalize(familyText);
        var given = Normalize(givenText);
        if (!FamilyName().IsMatch(family) || !GivenNames().IsMatch(given) ||
            OrganizationMarker().IsMatch(family) || OrganizationMarker().IsMatch(given))
        {
            return null;
        }

        return $"{given} {family}";
    }

    private static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\A[0-9]{4}-(?:[A-Z0-9]+-)?[0-9]{1,6}\z", RegexOptions.None, 1000)]
    private static partial Regex Number();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A" + FamilyNamePart + @"(?:[’' -]" + FamilyNamePart + @"){0,4}\z",
        RegexOptions.None, 1000)]
    private static partial Regex FamilyName();

    [GeneratedRegex(@"\A\p{Lu}[\p{Ll}\p{M}]+(?:[ ’'-]\p{Lu}[\p{Ll}\p{M}]+){0,3}\z", RegexOptions.None, 1000)]
    private static partial Regex GivenNames();

    [GeneratedRegex(@"\b(?:agence|association|cabinet|commune|conseil|direction|entreprise|fédération|fondation|groupe|ministère|région|sarl|sas|société|syndicat|université)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OrganizationMarker();
}
