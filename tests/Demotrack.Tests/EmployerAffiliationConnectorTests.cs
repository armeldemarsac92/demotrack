using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EmployerAffiliationConnectorTests
{
    private const string Home = """
        <nav><a href="/equipe">Notre équipe</a></nav>
        <footer><a href="/mentions">Mentions légales</a></footer>
        """;
    private const string Legal = """
        <main><h1>Mentions légales</h1><p>Éditeur : Société Exemple</p><p>SIREN : 123 456 789</p></main>
        <nav>Menu</nav><script>Éditeur étranger</script>
        """;
    private const string LinkedTeam = """
        <main><h1>Notre équipe</h1>
        <article><h2><a href="/jeanne"><span>Jeanne</span><span>Durand</span></a></h2></article>
        <article><h2>Camille Martin</h2><p>Autre fonction</p></article></main>
        """;
    private const string Profile = """
        <!doctype html><html><head><meta property="article:published_time" content="2026-12-19T13:00:00Z"></head>
        <body><main><article><header><h1><span>Jeanne</span><span>Durand</span></h1></header>
        <p>Directrice <strong>juridique</strong></p><script>Présidente</script><style>.dummy{}</style>
        <a href="/autre">Autre fonction</a><blockquote>Avis de client</blockquote>
        <aside>Autre personne</aside><article>Article voisin</article><p hidden>Ancienne fonction</p>
        </article></main></body></html>
        """;
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DedicatedProfileAndPublisherAreSeparateDocumentaryCaptures()
    {
        using var site = new Site(LinkedTeam, Profile);
        var connector = new EmployerAffiliationConnector(site, new CollectionClock());

        var result = await Read(connector);

        Assert.Equal("captured", result.Outcome);
        var publisher = Assert.IsType<EmployerAffiliationPage>(result.Publisher);
        var profile = Assert.IsType<EmployerAffiliationPage>(result.Profile);
        Assert.Equal("Mentions légales Éditeur : Société Exemple SIREN : 123 456 789", Assert.Single(publisher.Passages));
        Assert.Equal("Jeanne Durand Directrice juridique", Assert.Single(profile.Passages));
        Assert.Equal("mentions-legales", Assert.Single(publisher.Locators));
        Assert.Equal("profil-professionnel", Assert.Single(profile.Locators));
        Assert.StartsWith("123456789:mentions-legales:", publisher.Document.ExternalId);
        Assert.StartsWith("123456789:profil-professionnel:", profile.Document.ExternalId);
        Assert.Equal("https://employeur.example/mentions", publisher.Document.Url);
        Assert.Equal("https://employeur.example/jeanne", profile.Document.Url);
        Assert.Equal(Hash(Legal), publisher.Document.Sha256);
        Assert.Equal(Hash(Profile), profile.Document.Sha256);
        Assert.Equal(Now.ToString("O"), profile.Document.CollectedAt);
        Assert.Equal("2026-12-19T13:00:00.0000000+00:00", profile.Document.PublishedAt);
        Assert.Empty(profile.Document.License);

        site.Responses["/jeanne"] = () => new(HttpStatusCode.Gone);
        var removed = await Read(connector);
        Assert.Equal("incomplete-search", removed.Outcome);
        Assert.NotNull(removed.Publisher);
        Assert.Null(removed.Profile);
        Assert.Equal(2, site.Requests.Count(uri => uri.AbsolutePath == "/jeanne"));
    }

    [Fact]
    public async Task TeamCardExcludesOtherCardsAndIsReadAgainAfterRemoval()
    {
        const string team = """
            <section id="direction"><article><h2><span>Jeanne</span><span>Durand</span></h2>
            <div><span>Directrice</span><span>juridique</span></div><script>Présidente</script>
            <p><a href="/avis">Autre fonction</a></p><blockquote>Avis étranger</blockquote>
            <aside>Recommandation</aside></article><article><h2>Camille Martin</h2><p>Direction commerciale</p></article></section>
            <section id="autre"><article><h2>Jeanne Durand</h2><p>Fonction hors section</p></article></section>
            """;
        using var site = new Site(team, "");
        site.SetHtml("/", Home.Replace("/equipe", "/equipe#direction"));
        var connector = new EmployerAffiliationConnector(site, new CollectionClock());

        var result = await Read(connector);

        Assert.Equal("captured", result.Outcome);
        var card = Assert.IsType<EmployerAffiliationPage>(result.Profile);
        Assert.Equal("Jeanne Durand Directrice juridique", Assert.Single(card.Passages));
        Assert.Equal("carte-equipe", Assert.Single(card.Locators));
        Assert.Equal("https://employeur.example/equipe#direction", card.Document.Url);
        Assert.Equal(Hash(team), card.Document.Sha256);
        Assert.StartsWith("123456789:carte-equipe:", card.Document.ExternalId);
        Assert.Contains(":card:", card.Document.ExternalId);
        Assert.Null(card.Document.PublishedAt);
        Assert.Equal(3, site.Requests.Count);

        site.SetHtml("/equipe", "<section id='direction'><article><h2>Camille Martin</h2></article></section>");
        var removed = await Read(connector);
        Assert.Equal("no-documentary-claim", removed.Outcome);
        Assert.NotNull(removed.Publisher);
        Assert.Null(removed.Profile);
        Assert.Equal(2, site.Requests.Count(uri => uri.AbsolutePath == "/equipe"));
    }

    [Theory]
    [InlineData("<article><h2>Jeanne Durand</h2><p>Directrice</p></article><article><h2>Jeanne Durand</h2><p>Consultante</p></article>")]
    [InlineData("<article><a href='/jeanne'>Jeanne Durand</a></article><article><a href='/jeanne'>Jeanne Durand</a></article>")]
    [InlineData("<article><a href='/jeanne'>Jeanne Durand</a></article><article><h2>Jeanne Durand</h2><p>Consultante</p></article>")]
    public async Task CompetingMatchesAreAmbiguous(string cards)
    {
        using var site = new Site("<main><h1>Notre équipe</h1>" + cards + "</main>", Profile);
        var result = await Read(new EmployerAffiliationConnector(site, new CollectionClock()));

        Assert.Equal("incomplete-search", result.Outcome);
        Assert.NotNull(result.Publisher);
        Assert.Null(result.Profile);
        Assert.DoesNotContain(site.Requests, uri => uri.AbsolutePath == "/jeanne");
    }

    [Theory]
    [InlineData("https://ailleurs.example/jeanne", false)]
    [InlineData("http://employeur.example/jeanne", false)]
    [InlineData("https://annexe.employeur.example/jeanne", true)]
    [InlineData("http://employeur.example/jeanne", true)]
    public async Task LinksAndRedirectsStayOnTheHttpsOrigin(string destination, bool redirect)
    {
        using var site = new Site(redirect ? LinkedTeam : LinkedTeam.Replace("/jeanne", destination), Profile);
        if (redirect)
            site.Responses["/jeanne"] = () => new(HttpStatusCode.Found) { Headers = { Location = new Uri(destination) } };

        var result = await Read(new EmployerAffiliationConnector(site, new CollectionClock()));

        Assert.Equal("incomplete-search", result.Outcome);
        Assert.NotNull(result.Publisher);
        Assert.Null(result.Profile);
        Assert.All(site.Requests, uri =>
        {
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("employeur.example", uri.Host);
        });
        Assert.Equal(redirect ? 4 : 3, site.Requests.Count);
    }

    [Fact]
    public async Task PublisherAndTeamCannotResolveToTheSameDocument()
    {
        using var site = new Site(LinkedTeam, Profile);
        site.Responses["/mentions"] = () => new(HttpStatusCode.Found) { Headers = { Location = new Uri("/equipe", UriKind.Relative) } };

        var result = await Read(new EmployerAffiliationConnector(site, new CollectionClock()));

        Assert.Equal("incomplete-search", result.Outcome);
        Assert.Null(result.Publisher);
        Assert.Null(result.Profile);
    }

    [Fact]
    public async Task ProviderFailureIsExplicit()
    {
        using var site = new Site(LinkedTeam, Profile);
        site.Responses["/equipe"] = () => new(HttpStatusCode.ServiceUnavailable);
        var connector = new EmployerAffiliationConnector(site, new CollectionClock());
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Read(connector));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);

        site.Responses["/equipe"] = () => new(HttpStatusCode.TooManyRequests);
        await Assert.ThrowsAsync<PublicationRateLimitedException>(() => Read(connector));
    }

    private static Task<EmployerAffiliationSearch> Read(EmployerAffiliationConnector connector) =>
        connector.ReadAsync(new("http://employeur.example"), "123456789", "Jeanne", "Durand", "Société Exemple", default);

    private static string Hash(string html) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(html)));

    private sealed class CollectionClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Site : HttpMessageHandler
    {
        internal Dictionary<string, Func<HttpResponseMessage>> Responses { get; } = [];
        internal List<Uri> Requests { get; } = [];

        internal Site(string team, string profile)
        {
            SetHtml("/", Home);
            SetHtml("/mentions", Legal);
            SetHtml("/equipe", team);
            SetHtml("/jeanne", profile);
        }

        internal void SetHtml(string path, string html) => Responses[path] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var response = Responses.TryGetValue(uri.AbsolutePath, out var respond)
                ? respond() : new(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
