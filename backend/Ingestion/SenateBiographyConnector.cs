using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class SenateBiographyConnector(IHttpClientFactory clients, TimeProvider clock)
{
    private const int MaxPageBytes = 2 * 1024 * 1024;
    internal static readonly Uri SenateIndex = new("https://www.senat.fr/senateurs/senatl.html");
    private const int SenateTargetLimit = 10;

    public async IAsyncEnumerable<SenateBiographyResult> ReadSenateTargetsAsync(IReadOnlyList<SenateBiographyActor> actors,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var client = clients.CreateClient(SenatConnector.Source);
        var (indexHash, links) = await ReadSenateIndexAsync(client, token);
        var selected = actors.Where(actor => links.ContainsKey(actor.ExternalId)).Take(SenateTargetLimit);
        foreach (var actor in selected)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, token);
            var url = links[actor.ExternalId];
            SenateBiographyResult result;
            try
            {
                result = await ReadSenateProfileAsync(client, actor, url, indexHash, token);
            }
            catch (Exception exception) when (IsDiscoveryFailure(exception, token))
            {
                var status = exception is InvalidDataException or RegexMatchTimeoutException
                    ? "unverifiable"
                    : "unavailable";
                result = new SenateBiographyResult(actor, url, indexHash, status);
            }

            yield return result;
            if (result.Status == "unavailable")
            {
                yield break;
            }
        }
    }

    private static async Task<(string Hash, Dictionary<string, Uri> Links)> ReadSenateIndexAsync(HttpClient client,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(SenateIndex, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var (payload, html) = await ReadOfficialHtmlAsync(response, SenateIndex, timeout.Token);
        var index = MainContent().Match(NonContent().Replace(html, "")).Groups[1].Value;
        var links = SenateProfileLinks().Matches(index).GroupBy(match => match.Groups[2].Value.ToUpperInvariant())
            .Select(group => (Id: group.Key, Paths: group.Select(match => match.Groups[1].Value).Distinct().ToArray()))
            .Where(item => item.Paths.Length == 1)
            .ToDictionary(item => item.Id, item => new Uri(SenateIndex, item.Paths[0]), StringComparer.Ordinal);
        if (links.Count < 100)
        {
            throw new InvalidDataException("La liste alphabétique du Sénat n’a pas fourni assez de liens distincts.");
        }
        return (Convert.ToHexStringLower(SHA256.HashData(payload)), links);
    }

    private async Task<SenateBiographyResult> ReadSenateProfileAsync(HttpClient client, SenateBiographyActor actor,
        Uri url, string indexHash, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return new SenateBiographyResult(actor, url, indexHash, "unpublished");
        }
        response.EnsureSuccessStatusCode();
        var (payload, html) = await ReadOfficialHtmlAsync(response, url, timeout.Token);
        var main = MainContent().Match(NonContent().Replace(html, "")).Groups[1].Value;
        var headings = Headings().Matches(main);
        if (headings.Count != 1 || !string.Equals(
                SenateTitlePrefix().Replace(Normalize(headings[0].Groups[1].Value), ""), Normalize(actor.Name),
                StringComparison.OrdinalIgnoreCase))
        {
            return new SenateBiographyResult(actor, url, indexHash, "unverifiable");
        }

        var matches = SenateProfession().Matches(main);
        var profession = matches.Count == 1 ? Normalize(matches[0].Groups[1].Value) : "";
        if (profession.Length is < 2 or > 180 || !profession.Any(char.IsLetter) ||
            profession.Any(char.IsDigit) || profession.Contains('@') || profession.Contains('<') || profession.Contains('>'))
        {
            return new SenateBiographyResult(actor, url, indexHash, "unverifiable");
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var document = new SourceDocument($"biographies:senat:{actor.ExternalId}:{hash}", "Sénat",
            "Notices biographiques du Sénat", actor.ExternalId, url.AbsoluteUri, "Notice biographique du Sénat",
            clock.GetUtcNow().ToString("O"), null, url.Segments[^1], "Réutilisation à vérifier", hash);
        return new SenateBiographyResult(actor, url, indexHash, "profile-field-observed", document, profession);
    }

    private static bool IsDiscoveryFailure(Exception exception, CancellationToken token) =>
        exception is HttpRequestException or InvalidDataException or RegexMatchTimeoutException ||
        exception is OperationCanceledException && !token.IsCancellationRequested;

    private static async Task<(byte[] Payload, string Html)> ReadOfficialHtmlAsync(HttpResponseMessage response, Uri url,
        CancellationToken token)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "text/html")
        {
            throw new InvalidDataException("La requête officielle n’a pas renvoyé directement une page HTML complète.");
        }

        await response.Content.LoadIntoBufferAsync(MaxPageBytes, token);
        return (await response.Content.ReadAsByteArrayAsync(token), await response.Content.ReadAsStringAsync(token));
    }

    private static string Normalize(string text) => NormalizeText(WebUtility.HtmlDecode(Tags().Replace(text, "")));

    private static string NormalizeText(string text) => Whitespace().Replace(
        text.Replace('’', '\'').Normalize(NormalizationForm.FormC), " ").Trim();

    [GeneratedRegex(@"<!--[\s\S]*?-->|<(script|style|template)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<h1\b[^>]*>([\s\S]*?)</h1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Headings();

    [GeneratedRegex(@"<main\b[^>]*>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<a\b[^>]*\s+href\s*=\s*""(/senateur/[a-z_0-9]+?([0-9]{5}[a-z])\.html)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SenateProfileLinks();

    [GeneratedRegex(@"\A(?:M\.\s+|Mme\.?\s+)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SenateTitlePrefix();

    [GeneratedRegex(@"<dt\b[^>]*>\s*Profession(?:\s|&nbsp;)*:\s*</dt\s*>\s*<dd\b[^>]*>([\s\S]*?)</dd\s*>",
        RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SenateProfession();
}

internal sealed record SenateBiographyActor(string ExternalId, string Name, string DocumentId);

internal sealed record SenateBiographyResult(SenateBiographyActor Actor, Uri Url, string IndexSha256, string Status,
    SourceDocument? Document = null, string? Profession = null);
