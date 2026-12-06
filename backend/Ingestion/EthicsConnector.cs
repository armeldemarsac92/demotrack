using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record EthicsOpinion(string Id, string Number, string OpinionDate, string Category, string? Outcome,
    SourceDocument Document, string Locator, string ReferenceUrl);

internal sealed partial class EthicsConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "ethics";
    public const string CatalogueUrl = "https://www.hatvp.fr/consulter-les-deliberations-et-avis/";
    public const string TermsUrl = "https://www.hatvp.fr/mentions-legales/";
    private const int MaxCatalogueBytes = 2 * 1024 * 1024;
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    public async Task<IReadOnlyList<EthicsOpinion>> ReadAsync(CancellationToken cancellationToken)
    {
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
            clock.GetUtcNow().ToString("O"), null, "consulter-les-deliberations-et-avis",
            $"Mentions légales HATVP – droits de reproduction réservés et strictement limités ({TermsUrl})", hash);
        return ReadOpinions(html, document, timeout.Token);
    }

    private static EthicsOpinion[] ReadOpinions(string html, SourceDocument document, CancellationToken cancellationToken)
    {
        var table = Table().Match(html);
        if (!table.Success || !table.Value.Contains("Sens de l'avis", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Le tableau des délibérations et avis HATVP est absent ou son schéma a changé.");
        }

        var opinions = new Dictionary<string, EthicsOpinion>(StringComparer.Ordinal);
        foreach (Match row in Rows().Matches(table.Groups["rows"].Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var columns = Columns().Matches(row.Value);
            if (columns.Count != 5)
            {
                throw new InvalidDataException("Une ligne du tableau HATVP ne correspond pas au schéma attendu.");
            }

            var category = Normalize(columns[2].Groups[1].Value);
            if (category is not ("Reconversion professionnelle (agent)" or "Reconversion professionnelle (resp.)" or
                "Création / reprise d'entreprise" or "Prénomination" or "Avis sur une question déontologique"))
            {
                continue;
            }

            var link = Reference().Match(columns[1].Value);
            var number = Normalize(link.Groups["number"].Value);
            var outcome = Normalize(columns[4].Groups[1].Value);
            if (!Number().IsMatch(number) ||
                !DateOnly.TryParseExact(Normalize(columns[0].Groups[1].Value), "yyyy/MM/dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                !Uri.TryCreate(WebUtility.HtmlDecode(link.Groups["href"].Value), UriKind.Absolute, out var reference) ||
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
            var opinion = new EthicsOpinion(id, number, dateValue, category, outcome.Length == 0 ? null : outcome,
                document, $"Tableau des délibérations et avis, référence {number} du {dateValue}", referenceUrl);
            if (!opinions.TryAdd(id, opinion) && opinions[id] != opinion)
            {
                throw new InvalidDataException($"Le catalogue HATVP contient des métadonnées divergentes pour la référence {number}.");
            }
        }

        if (opinions.Count == 0)
        {
            throw new InvalidDataException("Le catalogue HATVP ne contient aucun avis déontologique exploitable.");
        }

        return opinions.Values.ToArray();
    }

    private static string Normalize(string html) => Whitespace().Replace(WebUtility.HtmlDecode(Tags().Replace(html, "")), " ").Trim();

    [GeneratedRegex("""<table\s+id=(?:"table-deliberations"|'table-deliberations'|table-deliberations)(?=\s|>)[^>]*>\s*<thead>[\s\S]*?</thead>\s*<tbody>(?<rows>[\s\S]*?)</tbody>\s*</table>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Table();

    [GeneratedRegex(@"<tr\b[^>]*>[\s\S]*?</tr>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Rows();

    [GeneratedRegex("""<div\s+class=(?:"col"|'col'|col)(?=\s|>)[^>]*>([\s\S]*?)</div>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Columns();

    [GeneratedRegex("""<a\b[^>]*?\bhref=(?:"(?<href>[^"]+)"|'(?<href>[^']+)'|(?<href>[^\s>]+))[^>]*>(?<number>[\s\S]*?)</a>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Reference();

    [GeneratedRegex(@"\A[0-9]{4}-(?:[A-Z0-9]+-)?[0-9]{1,6}\z", RegexOptions.None, 1000)]
    private static partial Regex Number();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}
