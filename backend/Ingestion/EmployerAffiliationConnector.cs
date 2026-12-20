using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed record EmployerAffiliationPage(SourceDocument Document, string[] Passages, string[] Locators);
internal sealed record EmployerAffiliationSearch(EmployerAffiliationPage? Publisher, EmployerAffiliationPage? Profile, string Outcome);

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
            return new(null, null, "incomplete-search");

        var origin = new UriBuilder(Uri.UriSchemeHttps, website.IdnHost).Uri;
        var fullName = Normalize($"{givenName} {familyName}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var home = await ReadPageAsync(origin, origin, timeout.Token);
        if (home is null || FindLink(home, origin, IsLegalLabel) is not { } legalLink ||
            legalLink == home.Url || await ReadPageAsync(legalLink, origin, timeout.Token) is not { } legal || SamePage(legal, home))
            return new(null, null, "incomplete-search");

        var publisher = Capture(legal, siren, employerName, "mentions-legales", legal.Document.Body!);
        if (FindLink(home, origin, IsTeamLabel, allowSection: true) is not { } teamLink)
            return new(publisher, null, "incomplete-search");
        var teamPage = WithoutFragment(teamLink);
        if (teamPage == legal.Url || teamPage == legalLink)
            return new(null, null, "incomplete-search");
        var team = teamPage == home.Url ? home : await ReadPageAsync(teamPage, origin, timeout.Token);
        if (team is null)
            return new(publisher, null, "incomplete-search");
        if (SamePage(team, legal))
            return new(null, null, "incomplete-search");
        if (TeamSection(team.Document, teamLink.Fragment) is not { } section)
            return new(publisher, null, "incomplete-search");

        bool MatchesName(IElement element) => IsEditorial(element) &&
            Normalize(EditorialText(element)).Equals(fullName, StringComparison.OrdinalIgnoreCase);
        var anchors = section.QuerySelectorAll("a[href]").Where(MatchesName).ToArray();
        var names = section.QuerySelectorAll("h1,h2,h3,h4,h5,h6").Where(MatchesName).ToArray();
        if (anchors.Length > 1 || names.Length > 1)
            return new(publisher, null, "incomplete-search");

        if (anchors is [var anchor])
        {
            // A linked name and its heading may identify the same card. Other concurrent matches are ambiguous.
            if (names is [var heading] && !heading.Contains(anchor) && !anchor.Contains(heading) &&
                (heading.Closest("article") is not { } linkedCard || anchor.Closest("article") != linkedCard))
                return new(publisher, null, "incomplete-search");
            if (FindLink(team.Url, origin, anchors) is not { } profileLink ||
                await ReadPageAsync(profileLink, origin, timeout.Token) is not { } profile ||
                SamePage(profile, legal) || SamePage(profile, team) || SamePage(profile, home))
                return new(publisher, null, "incomplete-search");
            var headings = profile.Document.QuerySelectorAll("h1").Where(MatchesName).ToArray();
            if (headings is not [var name] ||
                (name.Closest("article, section, main") ?? name.ParentElement) is not { } container)
                return new(publisher, null, "incomplete-search");
            return new(publisher, Capture(profile, siren, employerName, "profil-professionnel", container, name), "captured");
        }

        if (names.Length == 0)
            return new(publisher, null, "no-documentary-claim");
        if (names[0].Closest("article") is not { } card || !section.Contains(card))
            return new(publisher, null, "incomplete-search");
        var location = team with { Url = new UriBuilder(team.Url) { Fragment = teamLink.Fragment }.Uri };
        return new(publisher, Capture(location, siren, employerName, "carte-equipe", card, names[0], fullName), "captured");
    }

    private static bool SamePage(Page first, Page second) => first.Url == second.Url || first.Hash == second.Hash;

    private static EmployerAffiliationPage Capture(Page page, string siren, string employer, string kind, IElement section,
        IElement? nameHeading = null, string? cardName = null)
    {
        var text = EditorialText(section, element => nameHeading is not null &&
            (element.Matches("article") || element.Matches("a") && !nameHeading.Contains(element)));
        if (string.IsNullOrWhiteSpace(text) || text.Length > 40_000)
            throw new InvalidDataException("Le contenu du site employeur dépasse les limites de lecture.");
        var document = Reference(page, siren, employer, kind, kind);
        if (cardName is not null)
        {
            var key = document.ExternalId + ":card:" + Digest(Encoding.UTF8.GetBytes(cardName));
            document = document with { ExternalId = key, Id = $"{Source}:{key}:{page.Hash}" };
        }
        return new(document, [text], [kind]);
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

            PublicationRateLimitedException.ThrowIfLimited(response);
            if (response.StatusCode is HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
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
            .Where(anchor => matchesLabel(Normalize(EditorialText(anchor)))), allowSection);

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
        url is
        {
            Scheme: "https", HostNameType: UriHostNameType.Dns, IsDefaultPort: true,
            UserInfo.Length: 0, Query.Length: 0
        } && (allowSection || url.Fragment.Length == 0) &&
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
