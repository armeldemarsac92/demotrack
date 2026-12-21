using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed partial class BiographyConnector(IHttpClientFactory clients, TimeProvider clock,
    ILogger<BiographyConnector> logger)
{
    public const string Source = "biographies";
    public const string DefaultManifestPath = "Data/biographies.json";
    private const string BercyHost = "presse.economie.gouv.fr";
    private const string AgricultureHost = "agriculture.gouv.fr";
    private const int MaxProfiles = 20;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true
    };

    public async Task<BiographyCollection> ReadAsync(string manifestPath, CancellationToken cancellationToken,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null)
        => await ReadAsync(await LoadManifestAsync(manifestPath, cancellationToken), cancellationToken,
            read is null ? null : (_, notice, company, token) => read(notice, company, token), reportCorrection);

    internal static async Task<BiographyNotice[]> LoadManifestAsync(string manifestPath, CancellationToken cancellationToken)
    {
        await using var manifest = File.OpenRead(manifestPath);
        if (manifest.Length > 128 * 1024)
        {
            throw new InvalidDataException("Le manifeste biographique dépasse la taille maximale.");
        }

        var notices = await JsonSerializer.DeserializeAsync<BiographyNotice[]>(manifest, ManifestOptions, cancellationToken);
        if (notices is null)
            throw new InvalidDataException("Le manifeste doit contenir des notices biographiques distinctes.");
        return notices;
    }

    internal async Task<BiographyCollection> ReadAsync(BiographyNotice[] notices, CancellationToken cancellationToken,
        Func<BiographyNotice, BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read = null,
        Action<string>? reportCorrection = null, IReadOnlyDictionary<string, string>? expectedHashes = null)
    {
        if (notices.Length is 0 or > MaxProfiles || notices.Any(notice => notice is null) ||
            notices.Select(notice => notice.Id).Distinct(StringComparer.Ordinal).Count() != notices.Length ||
            notices.Select(notice => (notice.Url, Identity: notice.Url is { IsAbsoluteUri: true, Host: AgricultureHost }
                ? NoticeIdentity(notice).ToUpperInvariant() : "")).Distinct().Count() != notices.Length)
        {
            throw new InvalidDataException("Le manifeste doit contenir des notices biographiques distinctes.");
        }

        var bodaccEvidence = await BiographyBodaccEvidence.ReadManifestAsync(cancellationToken);
        using var client = clients.CreateClient(Source);
        var profiles = new List<BiographyProfile>(notices.Length);
        var gone = new List<string>();
        foreach (var notice in notices)
        {
            Validate(notice);
            var (profile, withdrawn) = await ReadNoticeAsync(client, notice, bodaccEvidence, cancellationToken,
                read is null ? null : (record, company, token) => read(notice, record, company, token),
                reportCorrection, expectedHashes?.GetValueOrDefault(notice.Id));
            if (profile is not null)
            {
                profiles.Add(profile);
            }
            else if (withdrawn)
                gone.Add(notice.Url.AbsoluteUri);
        }

        return new BiographyCollection(profiles, notices.Length) { Gone = gone.ToArray() };
    }

    private async Task<(BiographyProfile? Profile, bool Gone)> ReadNoticeAsync(HttpClient client, BiographyNotice notice,
        IReadOnlyDictionary<(string, string), BodaccCorroboration> bodaccEvidence, CancellationToken cancellationToken,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read, Action<string>? reportCorrection,
        string? expectedHash)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(notice.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            return (null, true);
        }
        response.EnsureSuccessStatusCode();
        var (payload, html) = await ReadOfficialHtmlAsync(response, notice.Url, timeout.Token);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        if (expectedHash is not null && hash != expectedHash)
            return (null, false);
        var page = NonContent().Replace(html, "");
        var identity = NoticeIdentity(notice);
        if (notice.Url.Host == AgricultureHost)
        {
            CheckAgricultureArticle(notice, page, identity);
        }
        else
        {
            if (!Headings().Matches(page).Any(heading => Normalize(heading.Groups[1].Value).Contains(identity, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"L’identité de la notice {notice.Id} n’a pas été retrouvée dans le titre.");
            }

            var paragraphs = ReadParagraphs(MainContent().Match(page).Groups[1].Value).ToArray();
            foreach (var position in notice.Positions)
            {
                CheckPositionEvidence(notice.Id, position, paragraphs);
            }

            if (notice.Url.Host == BercyHost)
            {
                var dates = BercyArticleDates().Matches(page);
                CheckBercyDate(notice.Id, dates, "published", notice.PublishedAt);
                CheckBercyDate(notice.Id, dates, "modified", notice.UpdatedAt);
            }
            else
            {
                var pageParagraphs = ReadParagraphs(page).ToArray();
                CheckPublicationDate(notice.Id, pageParagraphs, "Publié le ", notice.PublishedAt);
                CheckPublicationDate(notice.Id, pageParagraphs, "Mis à jour le ", notice.UpdatedAt);
            }
        }

        var document = new SourceDocument($"{Source}:{notice.Id}:{hash}", notice.Producer, "Notices biographiques institutionnelles",
            notice.Id, notice.Url.AbsoluteUri, notice.Title, clock.GetUtcNow().ToString("O"), notice.PublishedAt,
            notice.Url.Segments[^1], notice.License, hash);
        var positions = notice.Positions.Select(p => new BiographyPosition(p.Id, p.OrganizationId, p.OrganizationName,
            p.OrganizationType, p.Title, p.Sector, p.StartsAt, p.EndsAt, p.Locator)
        { Kind = p.Kind }).ToArray();
        for (var index = 0; index < positions.Length; index++)
        {
            var position = positions[index];
            if (bodaccEvidence.TryGetValue((notice.Id, position.Id), out var evidence) &&
                BiographyBodaccEvidence.Matches(evidence, notice, position))
                positions[index] = position with
                {
                    OrganizationAttestation = await ReadBodaccEvidenceAsync(client, evidence, notice, position, cancellationToken, read, reportCorrection)
                };
        }
        return (new BiographyProfile(notice.Id, notice.GivenName, notice.FamilyName, document, notice.UpdatedAt, positions), false);
    }

    private async Task<BiographyOrganizationAttestation?> ReadBodaccEvidenceAsync(HttpClient client, BodaccCorroboration evidence,
        BiographyNotice notice, BiographyPosition position, CancellationToken token,
        Func<BodaccNotice, BodaccCompany, CancellationToken, Task<BodaccAdministrationFact[]>>? read, Action<string>? reportCorrection)
    {
        try
        {
            return await BiographyBodaccEvidence.ObserveAsync(client, clock, evidence, notice, position, token, read, reportCorrection);
        }
        catch (Exception exception) when (IsDiscoveryFailure(exception, token) || exception is IOException or JsonException or BodaccHistoryIncompleteException)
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
        if (notice.Url is not
            {
                IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0,
                Query.Length: 0, Fragment.Length: 0, Host: "www.ecologie.gouv.fr" or "www.elysee.fr" or BercyHost or AgricultureHost
            } ||
            (notice.Url.Host == AgricultureHost &&
                (string.IsNullOrWhiteSpace(notice.AgricultureArticleTitle) || notice.PublishedAt is null || notice.UpdatedAt is not null)) ||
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
            var anchor = position.AgricultureParagraph;
            var shared = notice.Url.Host == AgricultureHost && anchor?.Workshop is not null;
            if (position.Id is null || !Slug().IsMatch(position.Id) ||
                position.OrganizationId is null || !Slug().IsMatch(position.OrganizationId) ||
                Missing(position.OrganizationName, position.OrganizationType, position.Title, position.Locator) ||
                position.Sector is not ("public" or "private") || position.Kind is not (null or "management" or "professional" or "parliamentary_mandate_summary") ||
                (position.Kind == "parliamentary_mandate_summary" && (position.Sector != "public" ||
                    position.StartsAt is null || position.EndsAt is null)) ||
                !ValidDate(position.StartsAt) || !ValidDate(position.EndsAt) ||
                EndsBeforeStart(position.StartsAt, position.EndsAt) ||
                position.Evidence is null || (shared ? position.Evidence.Length != 1 : position.Evidence.Length < 2) ||
                position.Evidence.Any(fragment => fragment is null || Normalize(fragment).Length < 3) ||
                (notice.Url.Host == AgricultureHost && (anchor is null || anchor.SectionId is null || !Slug().IsMatch(anchor.SectionId) ||
                    string.IsNullOrWhiteSpace(anchor.SectionTitle) ||
                    (anchor.Workshop is { } workshop && !ValidAgricultureWorkshop(workshop, position)))))
            {
                throw new InvalidDataException($"Fonction biographique invalide ({notice.Id}/{position.Id}).");
            }
        }
    }

    private static bool Missing(params string[] values) => values.Any(string.IsNullOrWhiteSpace);

    private static bool ValidAgricultureWorkshop(AgricultureWorkshop workshop, BiographySelection position) =>
        !Missing(workshop.Topic, workshop.TagPath, workshop.Formula, workshop.Title, workshop.OrganizationId, workshop.OrganizationName) &&
        WorkshopCoChairFormula().IsMatch(Normalize(workshop.Formula)) && WorkshopCoChairTitle().IsMatch(Normalize(workshop.Title)) &&
        position.Title == workshop.Title && position.OrganizationId == workshop.OrganizationId &&
        position.OrganizationName == workshop.OrganizationName && position.Sector == "public" &&
        position.Kind is null && position.StartsAt is null && position.EndsAt is null;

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

    private static bool ValidDate(string? value) => value is null || DateOnly.TryParseExact(ExpandDate(value),
        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static string ExpandDate(string value) => value.Length switch
    {
        4 => value + "-01-01",
        7 => value + "-01",
        _ => value
    };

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

    private static void CheckAgricultureArticle(BiographyNotice notice, string html, string identity)
    {
        using var document = new HtmlParser().ParseDocument(html);
        var article = document.QuerySelector("main article[typeof='schema:Article']");
        var header = article?.QuerySelector(".c-head");
        var title = header?.QuerySelector("h1");
        var date = header?.QuerySelector(".c-head__metas > span");
        var body = article?.QuerySelector(".node__body > .toc-filter");
        if (article?.GetAttribute("about") != notice.Url.AbsolutePath || title is null || date is null || body is null ||
            NormalizeText(title.TextContent) != Normalize(notice.AgricultureArticleTitle!) ||
            !MatchesFrenchDate(NormalizeText(date.TextContent), notice.PublishedAt!))
        {
            throw new InvalidDataException($"L’article ou la date éditoriale de la notice {notice.Id} n’a pas été retrouvé.");
        }

        var elements = body.Children.ToArray();
        var firstHeading = Array.FindIndex(elements, IsArticleHeading);
        foreach (var position in notice.Positions)
        {
            var anchor = position.AgricultureParagraph!;
            var heading = Array.FindIndex(elements, element => element.LocalName == "h2" && element.Id == anchor.SectionId);
            if (heading < 0 || NormalizeText(elements[heading].TextContent) != Normalize(anchor.SectionTitle))
            {
                throw new InvalidDataException($"La section biographique de la notice {notice.Id} n’a pas été retrouvée ({position.Locator}).");
            }

            if (anchor.Workshop is null)
            {
                var section = elements.Skip(heading + 1).TakeWhile(element => !IsArticleHeading(element));
                var claims = ReadNamedAgricultureClaims(section, identity, position);
                CheckPositionEvidence(notice.Id, position, claims);
            }
            else if (heading != firstHeading || heading == 0 || !MatchesAgricultureWorkshop(header!, elements[0], anchor.Workshop) ||
                !ReadSharedAgricultureClaims(elements[0], identity, anchor.Workshop.Formula)
                    .Contains(Normalize(position.Evidence.Single()), StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"La preuve de la fonction {notice.Id}/{position.Id} n’a pas été retrouvée ({position.Locator}).");
            }
        }
    }

    private static bool MatchesAgricultureWorkshop(IElement header, IElement introduction, AgricultureWorkshop workshop) =>
        introduction.LocalName == "p" && introduction.FirstElementChild is { LocalName: "strong" } topic &&
        NormalizeText(topic.TextContent).Trim('«', '»', ' ') == Normalize(workshop.Topic) &&
        header.QuerySelectorAll("a.fr-tag").Any(tag => tag.GetAttribute("href") == workshop.TagPath);

    private static bool IsArticleHeading(IElement element) => element.LocalName is "h1" or "h2" or "h3" or "h4" or "h5" or "h6";

    private static IEnumerable<string> ReadNamedAgricultureClaims(IEnumerable<IElement> section, string identity, BiographySelection position)
    {
        // The role and its dates must form one affirmative statement about the named person.
        var affiliation = $"^{Regex.Escape(identity)} (?:est|était|a été) (?:le |la |l')?{Regex.Escape(Normalize(position.Title))} "
            + $"(?:de la |de l'|de |du |des |d'|chez ){Regex.Escape(Normalize(position.OrganizationName))}"
            + AgricultureDateClause(position.StartsAt, "depuis|de|à partir de|à compter du")
            + AgricultureDateClause(position.EndsAt, "à|jusqu'au|jusqu'en") + "$";
        foreach (var paragraph in section.Where(element => element.LocalName == "p"))
        {
            var sentence = Sentences().Split(NormalizeText(paragraph.TextContent))[0];
            if (Regex.IsMatch(sentence, affiliation, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                yield return sentence;
            }
        }
    }

    private static IEnumerable<string> ReadSharedAgricultureClaims(IElement introduction, string identity, string sharedRole)
    {
        var rolePrefix = Normalize(sharedRole) + " ";
        var nameMarker = $"{identity}, ";
        foreach (var sentence in Sentences().Split(NormalizeText(introduction.TextContent)))
        {
            if (!sentence.StartsWith(rolePrefix, StringComparison.Ordinal) ||
                sentence[rolePrefix.Length..].Split(", et ", StringSplitOptions.None) is not [var first, var second] ||
                !first.Contains(", ", StringComparison.Ordinal) || !second.Contains(", ", StringComparison.Ordinal))
                continue;

            foreach (var participant in new[] { first, second })
            {
                if (participant.StartsWith(nameMarker, StringComparison.Ordinal))
                    yield return participant[nameMarker.Length..];
            }
        }
    }

    private static string AgricultureDateClause(string? expected, string introducers)
    {
        if (expected is null)
            return "";

        var french = CultureInfo.GetCultureInfo("fr-FR");
        var date = DateOnly.ParseExact(ExpandDate(expected), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var pattern = expected.Length switch { 4 => "yyyy", 7 => "MMMM yyyy", _ => "d MMMM yyyy" };
        return $",? (?:{introducers}) {Regex.Escape(date.ToString(pattern, french))}";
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

    private static string NoticeIdentity(BiographyNotice notice) => Normalize($"{notice.GivenName} {notice.FamilyName}");

    private static string Normalize(string text) => NormalizeText(WebUtility.HtmlDecode(Tags().Replace(text, "")));

    private static string NormalizeText(string text) => Whitespace().Replace(
        text.Replace('’', '\'').Normalize(NormalizationForm.FormC), " ").Trim();

    [GeneratedRegex(@"<!--[\s\S]*?-->|<(script|style|template)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<h1\b[^>]*>([\s\S]*?)</h1\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Headings();

    [GeneratedRegex(@"<main\b[^>]*>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"[.!?;](?:\s+|$)", RegexOptions.None, 1000)]
    private static partial Regex Sentences();

    [GeneratedRegex(@"\sest co-présidé(?:e)? par\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex WorkshopCoChairFormula();

    [GeneratedRegex(@"\ACoprésident(?:e)? de l'atelier(?:\s|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex WorkshopCoChairTitle();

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

internal sealed record BiographyCollection(IReadOnlyList<BiographyProfile> Profiles, int Received)
{
    public string[] Gone { get; init; } = [];
}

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
    string Title, string License, string? PublishedAt, string? UpdatedAt, BiographySelection[] Positions)
{
    public string? AgricultureArticleTitle { get; init; }
}

internal sealed record BiographySelection(string Id, string OrganizationId, string OrganizationName, string OrganizationType,
    string Title, string Sector, string? StartsAt, string? EndsAt, string Locator, string[] Evidence)
{
    public string? Kind { get; init; }
    public AgricultureParagraph? AgricultureParagraph { get; init; }
}

internal sealed record AgricultureParagraph(string SectionId, string SectionTitle, AgricultureWorkshop? Workshop);

internal sealed record AgricultureWorkshop(string Topic, string TagPath, string Formula, string Title,
    string OrganizationId, string OrganizationName);
