using System.Net;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class GroupeSosNewsConnectorTests
{
    private const string ArticlePath = "/actualites/partenariat/";
    private static readonly DateOnly Published = new(2025, 6, 1);
    private static readonly Uri Origin = new("https://www.groupe-sos.org");

    [Fact]
    public async Task MapsOnlyExplicitLocalAttributionsWithDatedArticleEvidence()
    {
        var clientFactory = new NewsSite(Article("""
            <p>Alice Martin et Camille Richard participent au projet avec Atelier Exemple.</p>
            <p>Pour Alice Martin, Directrice générale d’Atelier Exemple : « Nous soutenons le projet. »</p>
            <p>« Nous signons cette convention » précise Alexis Delorme, Président du Groupe Exemple.</p>
            <p>Pour Camille Richard, Directrice générale : « Atelier Exemple finance ce projet. »</p>
            <p>Pour Alice Martin, Directrice générale d’Atelier Exemple : « Nos équipes se préparent. »</p>
            <p>Pour Camille Richard, Directrice d’Atelier Exemple et Coopérative Exemple : « Nos équipes s’engagent. »</p>
            <p>Pour Jeanne Martin, chargée des relations avec les clients de Nexity : « Nous échangeons. »</p>
            """, """
            <div class="colonne_inner bordertoprouge">
                <p>« Nous sommes très heureux de participer. »</p>
                <p><strong>Nina Roy</strong>, Vice-présidente d’Initiative Exemple, chargée des entreprises.</p>
                <p><strong>Hugo Bernard</strong>, Président d’Autre Exemple.</p>
            </div>
            """));
        var connector = new GroupeSosNewsConnector(clientFactory, TimeProvider.System);

        var entry = Assert.Single(await connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));
        Assert.Equal(Published, entry.PublishedOn);
        Assert.Equal(ArticlePath, entry.ArticleUrl.AbsolutePath);
        Assert.Equal(["/actus/"], clientFactory.Requests);
        var snapshot = GroupeSosNewsObservations.BuildSnapshot(await connector.ReadArticleAsync(entry, CancellationToken.None));

        Assert.Equal("Groupe SOS", snapshot.Document.Producer);
        Assert.Equal("Un partenariat", snapshot.Document.Title);
        Assert.Equal(Published, snapshot.Document.PublishedOn);
        Assert.Equal(entry.ArticleUrl.AbsoluteUri, snapshot.Document.Url);
        Assert.Equal(entry.ArticleUrl.AbsoluteUri, Assert.Single(snapshot.DocumentWithdrawalAliases!));
        Assert.True(snapshot.TrackDocumentCorrections);
        Assert.Collection(snapshot.Observations.OfType<PositionObservation>(),
            position => AssertPosition(position, "Directrice générale", "Atelier Exemple", "Corps de l’actualité, paragraphe 2"),
            position => AssertPosition(position, "Président", "Groupe Exemple", "Corps de l’actualité, paragraphe 3"),
            position => AssertPosition(position, "Vice-présidente, chargée des entreprises", "Initiative Exemple",
                "Blocs de citation, paragraphe 2"));
        Assert.Equal(["Alice Martin", "Alexis Delorme", "Nina Roy"],
            snapshot.Observations.OfType<PersonObservation>().Select(person => person.FamilyName));
        Assert.All(snapshot.Observations.OfType<OrganizationObservation>(),
            organization => Assert.Empty(organization.RegistryIdentifiers));
    }

    [Theory]
    [InlineData("2 juin 2025", ArticlePath, false)]
    [InlineData("1 juin 2025", "/actualites/autre/", false)]
    [InlineData("1 juin 2025", ArticlePath, true)]
    public async Task RejectsAnArticleThatDoesNotMatchTheListedPublication(
        string displayedDate, string canonical, bool redirected)
    {
        var factory = new NewsSite(Article("<p>Une annonce.</p>", "", displayedDate, canonical), redirected);
        var connector = new GroupeSosNewsConnector(factory, TimeProvider.System);
        var entry = Assert.Single(await connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadArticleAsync(entry, CancellationToken.None));
    }

    [Theory]
    [InlineData("body")]
    [InlineData("flex")]
    [InlineData("footer")]
    [InlineData("tail")]
    [InlineData("paragraph")]
    public async Task RejectsAnIncompleteOrOversizedArticle(string missing)
    {
        var article = Article("<p>Une annonce.</p>", "");
        article = missing switch
        {
            "body" => article.Replace("Une annonce.", " "),
            "flex" => article.Replace("block_innertemplate", "unknown"),
            "footer" => article.Replace("id=\"footer\"", "id=\"missing-footer\""),
            "tail" => article[..article.IndexOf("</body>", StringComparison.Ordinal)],
            "paragraph" => article.Replace("Une annonce.", new string('a', 4_001)),
            _ => throw new ArgumentOutOfRangeException(nameof(missing))
        };
        var connector = new GroupeSosNewsConnector(new NewsSite(article), TimeProvider.System);
        var entry = Assert.Single(await connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadArticleAsync(entry, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsCatalogueThatLacksTheOfficialPaginationHolder()
    {
        var partial = NewsSite.Catalogue.Replace("paginationholder paginationholder_example", "missing");
        var connector = new GroupeSosNewsConnector(new NewsSite("", catalogue: partial), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));
    }

    [Fact]
    public async Task SelectsWholeEmployersInPublicCardsAndConfirmsTheExactDatedAttribution()
    {
        var factory = new NewsSite(Article("""
            <p>Pour Marie-Claire Guérin, Directrice générale d’Atelier Exemple : « Nous soutenons le projet. »</p>
            """, ""));
        var connector = new GroupeSosNewsConnector(factory, TimeProvider.System);
        var catalogue = await connector.ReadAffiliationCatalogueAsync(Published, Published.AddDays(1), CancellationToken.None);
        var lead = new GroupeSosAffiliationEnrichment.SearchLead("marie-claire guérin", "atelier exemple", Published.AddDays(-1));
        var other = new GroupeSosAffiliationEnrichment.SearchLead("nina roy", "cooperative du nord", Published);

        var candidate = Assert.Single(GroupeSosAffiliationEnrichment.SelectCandidates(catalogue, [lead]));
        Assert.Equal(ArticlePath, candidate.ArticleUrl.AbsolutePath);
        Assert.Single(GroupeSosAffiliationEnrichment.SelectCandidates(catalogue, [other]));
        Assert.Empty(GroupeSosAffiliationEnrichment.SelectCandidates(catalogue, [lead with { AfterOn = Published }]));
        Assert.Equal(["/actus/"], factory.Requests);

        var article = await connector.ReadArticleAsync(candidate, CancellationToken.None);
        Assert.True(GroupeSosAffiliationEnrichment.HasMatchingAttribution(article.Roles, Published, [other, lead]));
        Assert.False(GroupeSosAffiliationEnrichment.HasMatchingAttribution(article.Roles, Published,
            [lead with { Employer = other.Employer }, lead with { FullName = other.FullName }]));
        Assert.False(GroupeSosAffiliationEnrichment.HasMatchingAttribution(article.Roles, Published,
            [lead with { FullName = "marie claire guérin" }, lead with { FullName = "marie-claire guerin" }]));
        Assert.False(GroupeSosAffiliationEnrichment.HasMatchingAttribution(article.Roles, Published,
            [lead with { AfterOn = Published }]));
        Assert.Equal(["/actus/", ArticlePath], factory.Requests);
    }

    [Fact]
    public void SearchesTheVerifiedUsageNameAndPreservesTheQuotedEmployerLabel()
    {
        var after = Published.AddDays(-1);
        GroupeSosAffiliationEnrichment.SearchLead[] leads =
        [
            new("jeanne durand", "atelier conseil", after, "atelier conseil"),
            new("jeanne durand", "eclat studio", after, "éclat+ studio")
        ];
        var entry = new GroupeSosCatalogueEntry(Published, "Un projet avec Éclat+ Studio", new Uri("https://www.groupe-sos.org/actus/exemple/"));
        var role = new GroupeSosNewsRole("Jeanne Durand", "Directrice des opérations", "ÉCLAT+ STUDIO", "Paragraphe 1");

        Assert.Equal(entry, Assert.Single(GroupeSosAffiliationEnrichment.SelectCandidates([entry], leads)));
        Assert.True(GroupeSosAffiliationEnrichment.HasMatchingAttribution([role], Published, leads));
        Assert.True(GroupeSosAffiliationEnrichment.HasMatchingAttribution([role with { Organization = "Atelier Conseil" }], Published, leads));
        Assert.False(GroupeSosAffiliationEnrichment.HasMatchingAttribution([role with { Organization = "Éclat Studio" }], Published, leads));
        Assert.False(GroupeSosAffiliationEnrichment.HasMatchingAttribution([role with { Organization = "Eclat+ Studio" }], Published, leads));
    }

    [Fact]
    public async Task MissingPublicTeaserMakesTheAffiliationCatalogueIncomplete()
    {
        var partial = NewsSite.Catalogue.Replace("item_actus_content px-1", "private-metadata");
        var connector = new GroupeSosNewsConnector(new NewsSite("", catalogue: partial), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            connector.ReadAffiliationCatalogueAsync(Published, Published, CancellationToken.None));
        Assert.Single(await connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));
    }

    [Fact]
    public async Task FingerprintsEditorialContentAndAllowsACompleteArticleWithoutRoles()
    {
        var story = Article("<p>Une annonce.</p>", "<p>Suite de l’annonce.</p>");
        var shellChange = story.Replace("Fin de page", "Pied de page modifié").Replace("À lire aussi", "Autres pages");
        var editorialChange = story.Replace("Suite de l’annonce.", "Mise à jour de l’annonce.");
        var bodyChange = story.Replace("Une annonce.", "Une autre annonce.");

        async Task<GroupeSosNewsArticle> ReadArticle(string html)
        {
            var connector = new GroupeSosNewsConnector(new NewsSite(html), TimeProvider.System);
            var entry = Assert.Single(await connector.ReadCatalogueAsync(Published, Published, CancellationToken.None));
            return await connector.ReadArticleAsync(entry, CancellationToken.None);
        }

        var article = await ReadArticle(story);
        Assert.Empty(article.Roles);
        Assert.Equal(article.Document.Sha256, (await ReadArticle(shellChange)).Document.Sha256);
        Assert.NotEqual(article.Document.Sha256, (await ReadArticle(editorialChange)).Document.Sha256);
        Assert.NotEqual(article.Document.Sha256, (await ReadArticle(bodyChange)).Document.Sha256);
    }

    private static void AssertPosition(PositionObservation position, string title, string organization, string locator)
    {
        Assert.Equal(title, position.Title);
        Assert.Equal(organization, position.AffiliationOrganizationLabel);
        Assert.Equal(AffiliationIdentityRole.Mention, position.AffiliationIdentityRole);
        Assert.Equal(Published, position.SourcePublishedOn);
        Assert.Null(position.EffectiveFrom);
        Assert.Null(position.EffectiveTo);
        Assert.Equal(locator, position.Evidence.Locator);
        Assert.Equal(new ObservationWithdrawalKey("document", new Uri(Origin, ArticlePath).AbsoluteUri),
            Assert.Single(position.Evidence.WithdrawalKeys!));
    }

    private static string Article(string body, string columns, string date = "1 juin 2025", string canonical = ArticlePath)
        => $"""
            <html><head><link rel="canonical" href="{canonical}"></head><body>
            <div id="single_post">
                <div class="flexible_section block_innertemplate">
                    <header id="actus_tetiere"><h1>Un partenariat</h1></header>
                    <div id="actusdetail">
                        <h4 class="actus_liste_elem_cont_date">{date} • <a href="/actus/">ACTUALITÉS</a></h4>
                        <article class="actualites_content">{body}</article>
                    </div>
                </div>
                <div class="flexible_section block_columns">{columns}</div>
                <div class="flexible_section block_categorygrid">À lire aussi</div>
            </div>
            <footer id="footer">Fin de page</footer>
            </body></html>
            """;

    private sealed class NewsSite(string article, bool redirected = false, string? catalogue = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        public const string Catalogue = """
            <html><head><link rel="canonical" href="/actus/"></head><body>
            <div class="block_categorygrid">
                <div id="grid_example" class="flexible_section_content">
                    <div class="item elem-1"><div class="item_actus_content_outer">
                        <p class="small">2 juin 2025</p><h3>Un partenariat avec la Coopérative du Nord</h3>
                        <div class="item_actus_content px-1">Atelier Exemples annonce un autre projet.</div>
                        <a class="readmorebutton" href="/actualites/autre-pour-tou%c2%b7te%c2%b7s/">Lire la suite</a>
                    </div></div>
                    <div class="item elem-2"><div class="item_actus_content_outer">
                        <p class="small">1er juin 2025</p><h3>Un partenariat</h3>
                        <div class="item_actus_content px-1">L’Atelier Exemple, une entreprise locale, soutient le projet.</div>
                        <a class="readmorebutton" href="/actualites/partenariat/">Lire la suite</a>
                    </div></div>
                </div>
                <div class="paginationholder paginationholder_example"></div>
            </div>
            <footer id="footer"></footer>
            </body></html>
            """;

        public readonly List<string> Requests = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Empty(request.RequestUri!.Query);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            var html = path == "/actus/" ? catalogue ?? Catalogue : article;
            var finalRequest = redirected && path == ArticlePath
                ? new HttpRequestMessage(HttpMethod.Get, "https://example.test/actualites/partenariat/")
                : request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = finalRequest,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }
}
