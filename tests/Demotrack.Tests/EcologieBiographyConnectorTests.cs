using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EcologieBiographyConnectorTests
{
    [Fact]
    public async Task Capture_keeps_numbered_passages_and_identifies_an_officially_removed_notice()
    {
        const string index = """
            <main><h1><span>Ministres</span></h1>
              <h3 class="highlighted fr-card__title featured"><a href="/camille-tisserand">Camille Tisserand</a></h3>
              <h3 class='fr-card__title featured'><a href="/charlie-arnaud">Charlie Arnaud</a></h3>
            </main>
            """;
        const string page = """
            <main><article class="node--type-minister">
              <h1><span>Camille Tisserand</span></h1>
              <p>Publié le 15 octobre 2025</p>
              <p>Mis à jour le 8 novembre 2025</p>
              <h2>Parcours professionel</h2>
              <ul>
                <li>Chargée de mission</li>
                <li><strong>Directrice</strong> à l’Agence maritime des marais (2016-2018)</li>
              </ul>
            </article></main>
            """;
        using var archive = new BiographyPages(index, page);
        var connector = new EcologieBiographyConnector(archive, TimeProvider.System);

        var capture = await connector.CaptureAsync(CancellationToken.None);

        Assert.Equal(2, capture.Received);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(index))), capture.IndexSha256);
        Assert.Equal(["https://www.ecologie.gouv.fr/charlie-arnaud"], capture.Gone);
        var notice = Assert.Single(capture.Notices);
        Assert.Equal("Parcours professionel", notice.Section);
        Assert.Equal(["Chargée de mission", "Directrice à l’Agence maritime des marais (2016-2018)"], notice.CareerItems);
        Assert.Equal("https://www.ecologie.gouv.fr/camille-tisserand", notice.Document.Url);
        Assert.Equal("2025-10-15", notice.Document.PublishedAt);
        Assert.Equal("2025-11-08", notice.UpdatedAt);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(page))), notice.Document.Sha256);
    }

    [Fact]
    public void Repeated_roles_keep_both_locations_and_the_acronym_definition()
    {
        var full = new BiographyPosition("role", "agency", "Agence maritime des marais", "Organisme",
            "Directrice", "unknown", "2016", "2018", "Élément 1");
        var repeated = full with
        {
            Locator = "Élément 2",
            OrganizationAcronym = "AMM",
            OrganizationAcronymLocator = "Élément 3"
        };

        var merged = Assert.Single(EcologieBiographyConnector.ConsolidateDocumentedRoles([full, repeated]));

        Assert.Equal("Élément 1\nÉlément 2", merged.Locator);
        Assert.Equal("AMM", merged.OrganizationAcronym);
        Assert.Equal("Élément 3", merged.OrganizationAcronymLocator);
    }

    private sealed class BiographyPages(string index, string notice) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/charlie-arnaud")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone) { RequestMessage = request });

            var html = request.RequestUri.AbsolutePath switch
            {
                "/ministres" => index,
                "/camille-tisserand" => notice,
                _ => throw new InvalidOperationException("Unexpected biography URL.")
            };
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html"),
                RequestMessage = request
            });
        }
    }
}
