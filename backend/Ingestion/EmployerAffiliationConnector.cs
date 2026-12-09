using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record EmployerAffiliationEvidence(SourceDocument PublisherDocument, string PublisherLocator,
    SourceDocument ProfileDocument, string ProfileLocator, string Role, DateOnly? StartedOn,
    string? StartPrecision, string? StartRaw);

internal enum EmployerAffiliationSearchStatus
{
    Complete,
    Incomplete,
    PublisherUnverified
}

internal sealed record EmployerAffiliationSearch(EmployerAffiliationEvidence? Evidence,
    EmployerAffiliationSearchStatus Status = EmployerAffiliationSearchStatus.Complete);

internal sealed partial class EmployerAffiliationConnector
{
    public const string Source = "employer-affiliation";
    private const int MaxHtmlBytes = 512 * 1024;
    private const int MaxRedirects = 2;
    private static readonly HttpClient PublicClient = CreatePublicClient();
    private readonly HttpClient client;
    private readonly TimeProvider clock;

    public EmployerAffiliationConnector(TimeProvider clock) : this(PublicClient, clock) { }

    internal EmployerAffiliationConnector(HttpMessageHandler handler, TimeProvider clock)
        : this(new HttpClient(handler, disposeHandler: false), clock) { }

    private EmployerAffiliationConnector(HttpClient client, TimeProvider clock)
    {
        this.client = client;
        this.clock = clock;
    }

    public async Task<EmployerAffiliationSearch> ReadAsync(Uri website, string siren, string givenName,
        string familyName, string employerName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (website is not { IsAbsoluteUri: true, HostNameType: UriHostNameType.Dns, IsDefaultPort: true, UserInfo.Length: 0 } ||
            website.Scheme is not ("http" or "https") || !website.IdnHost.Contains('.') ||
            siren.Length != 9 || !siren.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(employerName) ||
            string.IsNullOrWhiteSpace(givenName) || string.IsNullOrWhiteSpace(familyName))
            return new(null, EmployerAffiliationSearchStatus.Incomplete);

        var origin = new UriBuilder(Uri.UriSchemeHttps, website.IdnHost).Uri;
        var fullName = Normalize($"{givenName} {familyName}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var home = await ReadPageAsync(origin, origin, timeout.Token);
            if (home is null || FindLink(home, origin, IsLegalLabel) is not { } legalLink ||
                FindLink(home, origin, IsTeamLabel, allowSection: true) is not { } teamLink)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);

            var teamPage = WithoutFragment(teamLink);
            if (legalLink == teamPage)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);

            var legal = await ReadPageAsync(legalLink, origin, timeout.Token);
            if (legal is null)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);
            if (FindPublisher(legal.Document, siren) is not { } publisherLocator)
                return new(null, EmployerAffiliationSearchStatus.PublisherUnverified);

            var team = teamPage == home.Url ? home : await ReadPageAsync(teamPage, origin, timeout.Token);
            if (team is null || team.Url == legal.Url)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);
            if (FindTeamSection(team.Document, teamLink.Fragment, out var historicalTeam) is not { } teamSection)
                return new(null, historicalTeam ? EmployerAffiliationSearchStatus.Complete : EmployerAffiliationSearchStatus.Incomplete);

            var publisher = Reference(legal, siren, employerName, "mentions-legales", "Mentions légales");
            var profileAnchors = teamSection.QuerySelectorAll("a[href]").Where(anchor =>
                IsTeamContent(teamSection, anchor) && Normalize(anchor.TextContent).Equals(fullName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (profileAnchors.Length == 0)
            {
                if (FindTeamCardRole(teamSection, fullName) is not { } title)
                    return new(null);

                var location = team with { Url = new UriBuilder(team.Url) { Fragment = teamLink.Fragment }.Uri };
                return new(new EmployerAffiliationEvidence(publisher, publisherLocator,
                    Reference(location, siren, employerName, "carte-equipe", "Notre équipe", includePublishedAt: false),
                    $"Rubrique « Notre équipe », carte « {fullName} », fonction", title, null, null, null));
            }

            if (FindLink(team.Url, origin, profileAnchors) is not { } profileLink)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);

            var profile = profileLink == team.Url ? team : await ReadPageAsync(profileLink, origin, timeout.Token);
            if (profile is null || profile.Url == legal.Url)
                return new(null, EmployerAffiliationSearchStatus.Incomplete);
            if (FindRole(profile.Document, fullName, Normalize(givenName), profile.CollectedAt) is not { } role)
                return new(null);

            return new(new EmployerAffiliationEvidence(publisher, publisherLocator,
                Reference(profile, siren, employerName, "profil-professionnel", fullName),
                "Titre du profil et premier paragraphe", role.Title, role.StartedOn,
                role.StartedOn.HasValue ? "month" : null, role.StartRaw));
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Le site de l’employeur n’a pas répondu dans le délai de collecte.", error);
        }
        catch (HttpRequestException error) when (error.InnerException is NonPublicAddressException)
        {
            return new(null, EmployerAffiliationSearchStatus.Incomplete);
        }
        catch (IOException) when (!token.IsCancellationRequested)
        {
            return new(null, EmployerAffiliationSearchStatus.Incomplete);
        }
    }

    private async Task<Page?> ReadPageAsync(Uri url, Uri origin, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("text/html");
            request.Headers.UserAgent.ParseAdd("Demotrack/1.0");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.RequestMessage?.RequestUri != url)
                return null;

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects == MaxRedirects || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(url, location, out var redirected) || !IsWithinOrigin(redirected, origin))
                    return null;

                url = redirected;
                continue;
            }

            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "text/html" ||
                response.Content.Headers.ContentLength > MaxHtmlBytes)
                return null;

            using var body = await response.Content.ReadAsStreamAsync(token);
            var bytes = new byte[MaxHtmlBytes + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (length == bytes.Length || response.Content.Headers.ContentLength is long expectedLength && length != expectedLength)
                return null;

            var collectedAt = clock.GetUtcNow();
            using var html = new MemoryStream(bytes, 0, length, writable: false);
            var document = await new HtmlParser().ParseDocumentAsync(html, token);
            return string.IsNullOrWhiteSpace(document.Body?.TextContent)
                ? null
                : new Page(url, document, Digest(bytes.AsSpan(0, length)), collectedAt);
        }
    }

    private static Uri? FindLink(Page page, Uri origin, Func<string, bool> matchesLabel, bool allowSection = false) =>
        FindLink(page.Url, origin, page.Document.QuerySelectorAll("a[href]")
            .Where(anchor => matchesLabel(Normalize(anchor.TextContent))), allowSection);

    private static Uri? FindLink(Uri page, Uri origin, IEnumerable<IElement> anchors, bool allowSection = false)
    {
        Uri? match = null;
        foreach (var anchor in anchors)
        {
            if (!Uri.TryCreate(page, anchor.GetAttribute("href"), out var url) ||
                !IsWithinOrigin(url, origin, allowSection) ||
                (match is not null && match.AbsoluteUri != url.AbsoluteUri))
                return null;

            match = url;
        }
        return match;
    }

    private static Uri WithoutFragment(Uri url) =>
        url.Fragment.Length == 0 ? url : new UriBuilder(url) { Fragment = "" }.Uri;

    private static bool IsWithinOrigin(Uri url, Uri origin, bool allowSection = false) =>
        url is { Scheme: "https", HostNameType: UriHostNameType.Dns, IsDefaultPort: true,
            UserInfo.Length: 0, Query.Length: 0 } && (allowSection || url.Fragment.Length == 0) &&
        url.IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static SourceDocument Reference(Page page, string siren, string producer, string kind, string title,
        bool includePublishedAt = true)
    {
        var externalId = $"{siren}:{kind}:{Digest(Encoding.UTF8.GetBytes(page.Url.AbsoluteUri))}";
        return new SourceDocument($"{Source}:{externalId}:{page.Hash}", producer, "Site de l’employeur", externalId,
            page.Url.AbsoluteUri, title, page.CollectedAt.ToString("O"), includePublishedAt ? PublishedAt(page) : null,
            $"{kind}.html", "", page.Hash);
    }

    private static string? PublishedAt(Page page)
    {
        var tags = page.Document.Head?.QuerySelectorAll("meta[property='article:published_time']");
        var value = tags is { Length: 1 } ? tags[0].GetAttribute("content") : null;
        return value is not null && PublicationTimestamp().IsMatch(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) &&
            timestamp <= page.CollectedAt ? timestamp.ToString("O") : null;
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record Page(Uri Url, IDocument Document, string Hash, DateTimeOffset CollectedAt);
}
