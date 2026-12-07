using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class BiographyConnector(IHttpClientFactory clients, TimeProvider clock,
    ILogger<BiographyConnector> logger)
{
    public const string Source = "biographies";
    public const string DefaultManifestPath = "Data/biographies.json";
    private const string BercyHost = "presse.economie.gouv.fr";
    private const string PapinAgricultureUrl = "https://agriculture.gouv.fr/egalim-rendre-les-prix-dachat-des-produits-agricoles-plus-remunerateurs-pour-les-agriculteurs";
    private const int MaxProfiles = 20;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true
    };

    public async Task<BiographyCollection> ReadAsync(string manifestPath, CancellationToken cancellationToken)
    {
        await using var manifest = File.OpenRead(manifestPath);
        if (manifest.Length > 128 * 1024)
        {
            throw new InvalidDataException("Le manifeste biographique dépasse la taille maximale.");
        }

        var notices = await JsonSerializer.DeserializeAsync<BiographyNotice[]>(manifest, ManifestOptions, cancellationToken);
        if (notices is null || notices.Length is 0 or > MaxProfiles || notices.Any(notice => notice is null) ||
            notices.Select(notice => notice.Id).Distinct(StringComparer.Ordinal).Count() != notices.Length ||
            notices.Select(notice => notice.Url).Distinct().Count() != notices.Length)
        {
            throw new InvalidDataException("Le manifeste doit contenir des notices biographiques distinctes.");
        }

        var bodaccEvidence = await BiographyBodaccEvidence.ReadManifestAsync(cancellationToken);
        using var client = clients.CreateClient(Source);
        var profiles = new List<BiographyProfile>(notices.Length);
        foreach (var notice in notices)
        {
            Validate(notice);
            var profile = await ReadNoticeAsync(client, notice, bodaccEvidence, cancellationToken);
            if (profile is not null)
            {
                profiles.Add(profile);
            }
        }

        return new BiographyCollection(profiles, notices.Length);
    }

    private async Task<BiographyProfile?> ReadNoticeAsync(HttpClient client, BiographyNotice notice,
        IReadOnlyDictionary<(string, string), BodaccCorroboration> bodaccEvidence, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(notice.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        var (payload, html) = await ReadOfficialHtmlAsync(response, notice.Url, timeout.Token);
        var page = NonContent().Replace(html, "");
        var identity = Normalize($"{notice.GivenName} {notice.FamilyName}");
        var content = MainContent().Match(page).Groups[1].Value;
        var papinAgricultureNotice = notice.Url.AbsoluteUri == PapinAgricultureUrl;
        if (papinAgricultureNotice)
        {
            CheckPapinAgricultureNotice(notice, content, identity);
        }
        else if (!Headings().Matches(page).Any(heading => Normalize(heading.Groups[1].Value).Contains(identity, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"L’identité de la notice {notice.Id} n’a pas été retrouvée dans le titre.");
        }

        if (!papinAgricultureNotice)
        {
            var paragraphs = ReadParagraphs(content).ToArray();
            foreach (var position in notice.Positions)
            {
                CheckPositionEvidence(notice.Id, position, paragraphs);
            }
        }

        if (notice.Url.Host == BercyHost)
        {
            var dates = BercyArticleDates().Matches(page);
            CheckBercyDate(notice.Id, dates, "published", notice.PublishedAt);
            CheckBercyDate(notice.Id, dates, "modified", notice.UpdatedAt);
        }
        else if (!papinAgricultureNotice)
        {
            var pageParagraphs = ReadParagraphs(page).ToArray();
            CheckPublicationDate(notice.Id, pageParagraphs, "Publié le ", notice.PublishedAt);
            CheckPublicationDate(notice.Id, pageParagraphs, "Mis à jour le ", notice.UpdatedAt);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var document = new SourceDocument($"{Source}:{notice.Id}:{hash}", notice.Producer, "Notices biographiques institutionnelles",
            notice.Id, notice.Url.AbsoluteUri, notice.Title, clock.GetUtcNow().ToString("O"), notice.PublishedAt,
            notice.Url.Segments[^1], notice.License, hash);
        var positions = notice.Positions.Select(p => new BiographyPosition(p.Id, p.OrganizationId, p.OrganizationName,
            p.OrganizationType, p.Title, p.Sector, p.StartsAt, p.EndsAt, p.Locator) { Kind = p.Kind }).ToArray();
        for (var index = 0; index < positions.Length; index++)
        {
            var position = positions[index];
            if (bodaccEvidence.TryGetValue((notice.Id, position.Id), out var evidence) &&
                BiographyBodaccEvidence.Matches(evidence, notice, position))
                positions[index] = position with
                {
                    OrganizationAttestation = await ReadBodaccEvidenceAsync(client, evidence, notice, position, cancellationToken)
                };
        }
        return new BiographyProfile(notice.Id, notice.GivenName, notice.FamilyName, document, notice.UpdatedAt, positions);
    }

    private async Task<BiographyOrganizationAttestation?> ReadBodaccEvidenceAsync(HttpClient client, BodaccCorroboration evidence,
        BiographyNotice notice, BiographyPosition position, CancellationToken token)
    {
        try
        {
            return await BiographyBodaccEvidence.ObserveAsync(client, clock, evidence, notice, position, token);
        }
        catch (Exception exception) when (IsDiscoveryFailure(exception, token) || exception is IOException or JsonException)
        {
            logger.LogWarning("Attestations BODACC indisponibles pour le rattachement de l’entreprise ({ErrorType}).",
                exception.GetType().Name);
            return null;
        }
    }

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

    private static void Validate(BiographyNotice notice)
    {
        if (notice.Url is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0, Host: "www.ecologie.gouv.fr" or "www.elysee.fr" or BercyHost or "agriculture.gouv.fr" } ||
            (notice.Url.Host == "agriculture.gouv.fr" && notice.Url.AbsoluteUri != PapinAgricultureUrl) ||
            notice.Id is null || !Slug().IsMatch(notice.Id) ||
            Missing(notice.GivenName, notice.FamilyName, notice.Producer, notice.License, notice.Title) ||
            !ValidPublicationDate(notice.PublishedAt) || !ValidPublicationDate(notice.UpdatedAt) ||
            notice.Positions is null || notice.Positions.Length is < 2 or > 20 ||
            notice.Positions.Any(position => position is null) ||
            !notice.Positions.Any(position => position.Sector == "public") ||
            !notice.Positions.Any(position => position.Sector == "private") ||
            notice.Positions.Select(position => position.Id).Distinct(StringComparer.Ordinal).Count() != notice.Positions.Length)
        {
            throw new InvalidDataException($"Notice biographique invalide ({notice.Id}).");
        }

        foreach (var position in notice.Positions)
        {
            if (position.Id is null || !Slug().IsMatch(position.Id) ||
                position.OrganizationId is null || !Slug().IsMatch(position.OrganizationId) ||
                Missing(position.OrganizationName, position.OrganizationType, position.Title, position.Locator) ||
                position.Sector is not ("public" or "private") || position.Kind is not (null or "management" or "professional") ||
                !ValidDate(position.StartsAt) || !ValidDate(position.EndsAt) ||
                EndsBeforeStart(position.StartsAt, position.EndsAt) ||
                position.Evidence is null || position.Evidence.Length < 2 ||
                position.Evidence.Any(fragment => fragment is null || Normalize(fragment).Length < 3))
            {
                throw new InvalidDataException($"Fonction biographique invalide ({notice.Id}/{position.Id}).");
            }
        }
    }

    private static bool Missing(params string[] values) => values.Any(string.IsNullOrWhiteSpace);

    private static bool EndsBeforeStart(string? start, string? end)
    {
        if (start is null || end is null)
        {
            return false;
        }

        var commonPrecision = Math.Min(start.Length, end.Length);
        return string.CompareOrdinal(end[..commonPrecision], start[..commonPrecision]) < 0;
    }

    private static bool ValidPublicationDate(string? value) => value is null || value.Length == 10 && ValidDate(value);

    private static bool ValidDate(string? value) => value is null || DateOnly.TryParseExact(value switch
    {
        { Length: 4 } => value + "-01-01",
        { Length: 7 } => value + "-01",
        _ => value
    }, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static void CheckPublicationDate(string id, string[] paragraphs, string label, string? expected)
    {
        if (expected is null)
        {
            return;
        }

        var displayed = paragraphs.FirstOrDefault(paragraph => paragraph.StartsWith(label, StringComparison.Ordinal));
        if (displayed is null || !MatchesFrenchDate(displayed[label.Length..], expected))
        {
            throw new InvalidDataException($"La date éditoriale de la notice {id} n’a pas été retrouvée ({label.TrimEnd()}).");
        }
    }

    private static bool MatchesFrenchDate(string displayed, string expected) =>
        DateOnly.TryParseExact(displayed, ["d MMMM yyyy", "dd MMMM yyyy"], CultureInfo.GetCultureInfo("fr-FR"),
            DateTimeStyles.None, out var date) && date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == expected;

    private static void CheckPositionEvidence(string noticeId, BiographySelection position, IEnumerable<string> paragraphs)
    {
        var evidence = position.Evidence.Select(Normalize).ToArray();
        if (!paragraphs.Any(paragraph => evidence.All(fragment => paragraph.Contains(fragment, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException($"La preuve de la fonction {noticeId}/{position.Id} n’a pas été retrouvée ({position.Locator}).");
    }

    private static void CheckPapinAgricultureNotice(BiographyNotice notice, string content, string identity)
    {
        var article = AgricultureArticle().Match(content).Groups[1].Value;
        var title = Normalize(Headings().Match(article).Groups[1].Value);
        var date = Normalize(AgricultureDate().Match(article).Groups[1].Value);
        var introduction = Normalize(AgricultureIntroduction().Match(article).Groups[1].Value);
        var biography = AgricultureBiography().Match(article);
        var heading = Normalize(biography.Groups[1].Value);
        var nominativeParagraphs = ReadParagraphs(biography.Groups[2].Value)
            .Where(paragraph => paragraph.StartsWith($"{identity} est le président-directeur général de Système U, depuis 2005.", StringComparison.Ordinal));
        if (notice.Id != "papin-serge" || identity != "Serge Papin" ||
            title != "#EGalim : Rendre les prix d'achat des produits agricoles plus rémunérateurs pour les agriculteurs" ||
            heading != "Les parcours des co-présidents" ||
            notice.PublishedAt is null || !MatchesFrenchDate(date, notice.PublishedAt) || notice.UpdatedAt is not null)
        {
            throw new InvalidDataException($"La section biographique ou la date éditoriale de la notice {notice.Id} n’a pas été retrouvée.");
        }

        foreach (var position in notice.Positions)
        {
            var paragraphs = position switch
            {
                { Id: "direction-systeme-u", OrganizationId: "systeme-u", OrganizationName: "Système U",
                    Title: "Président-directeur général", Sector: "private", StartsAt: "2005", EndsAt: null } => nominativeParagraphs,
                { Id: "copresidence-atelier-egalim", OrganizationId: "etats-generaux-alimentation",
                    OrganizationName: "États généraux de l’alimentation", Title: "Coprésident de l’atelier sur la rémunération des produits agricoles", Sector: "public",
                    StartsAt: null, EndsAt: null } when introduction.Contains($"et {identity}, président directeur général de l'enseigne Système U.", StringComparison.Ordinal) => [introduction],
                _ => []
            };
            CheckPositionEvidence(notice.Id, position, paragraphs);
        }
    }

    private static void CheckBercyDate(string id, MatchCollection dates, string property, string? expected)
    {
        if (expected is null)
        {
            return;
        }

        var value = dates.FirstOrDefault(date => date.Groups[1].Value == property)?.Groups[2].Value;
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != expected)
        {
            throw new InvalidDataException($"La métadonnée article:{property}_time de la notice {id} ne correspond pas au manifeste.");
        }
    }

    private static IEnumerable<string> ReadParagraphs(string html) =>
        Paragraphs().Matches(html).Select(paragraph => Normalize(paragraph.Groups[2].Value));

    private static string Normalize(string text) => Whitespace().Replace(
        WebUtility.HtmlDecode(Tags().Replace(text, "")).Replace('’', '\'').Normalize(NormalizationForm.FormC), " ").Trim();

    [GeneratedRegex(@"<!--[\s\S]*?-->|<(script|style|template)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<h1\b[^>]*>([\s\S]*?)</h1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Headings();

    [GeneratedRegex(@"<main\b[^>]*>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"<article\b[^>]*>([\s\S]*?)</article\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex AgricultureArticle();

    [GeneratedRegex(@"<p\b[^>]*\sclass=""c-head__metas\b[^""]*""[^>]*>\s*<span>([^<]+)</span>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex AgricultureDate();

    [GeneratedRegex(@"<div\s+class=""toc-filter"">\s*<p\b[^>]*>([\s\S]*?)</p\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex AgricultureIntroduction();

    [GeneratedRegex(@"<h2\b[^>]*\sid=""section-2""[^>]*>([\s\S]*?)</h2\s*>([\s\S]*?)(?=<h[1-6]\b|\z)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex AgricultureBiography();

    [GeneratedRegex(@"<meta\s+property=""article:(published|modified)_time""\s+content=""([^""]+)""\s*/?>", RegexOptions.None, 1000)]
    private static partial Regex BercyArticleDates();

    [GeneratedRegex(@"<(p|li)\b[^>]*>((?:(?!</?(?:p|li)\b)[\s\S])*)</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Paragraphs();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.None, 1000)]
    private static partial Regex Slug();
}

internal sealed record BiographyCollection(IReadOnlyList<BiographyProfile> Profiles, int Received);

internal sealed record BiographyProfile(string Id, string GivenName, string FamilyName, SourceDocument Document,
    string? UpdatedAt, IReadOnlyList<BiographyPosition> Positions);

internal sealed record BiographyPosition(string Id, string OrganizationId, string OrganizationName, string OrganizationType,
    string Title, string Sector, string? StartsAt, string? EndsAt, string Locator)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Excerpt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupId { get; init; }

    [JsonIgnore]
    public string? OrganizationDesignation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BiographyOrganizationAttestation? OrganizationAttestation { get; init; }

    public string? StartPrecision => Precision(StartsAt);
    public string? EndPrecision => Precision(EndsAt);

    private static string? Precision(string? date) => date?.Length switch
    {
        4 => "year",
        7 => "month",
        10 => "day",
        _ => null
    };
}

internal sealed record BiographyNotice(string Id, string GivenName, string FamilyName, Uri Url, string Producer,
    string Title, string License, string? PublishedAt, string? UpdatedAt, BiographySelection[] Positions);

internal sealed record BiographySelection(string Id, string OrganizationId, string OrganizationName, string OrganizationType,
    string Title, string Sector, string? StartsAt, string? EndsAt, string Locator, string[] Evidence)
{
    public string? Kind { get; init; }
}
