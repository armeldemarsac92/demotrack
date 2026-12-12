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
              <h3 class="fr-card__title"><a href="/camille-tisserand">Camille Tisserand</a></h3>
              <h3 class="fr-card__title"><a href="/charlie-arnaud">Charlie Arnaud</a></h3>
            </main>
            """;
        const string page = """
            <main><article class="node--type-minister">
              <h1><span>Camille Tisserand</span></h1>
              <p>Publié le 15 octobre 2025</p>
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
        Assert.Equal(["https://www.ecologie.gouv.fr/charlie-arnaud"], capture.Gone);
        var notice = Assert.Single(capture.Notices);
        Assert.Equal("Parcours professionel", notice.Section);
        Assert.Equal(["Chargée de mission", "Directrice à l’Agence maritime des marais (2016-2018)"], notice.CareerItems);
        Assert.Equal("2025-10-15", notice.Document.PublishedAt);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(page))), notice.Document.Sha256);
    }

    [Fact]
    public void Expands_a_notice_acronym_without_replacing_the_local_employer()
    {
        var local = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Chargée de mission à l’Agence maritime des marais (AMM) de Port-Fleuri (2012-2016)", "Camille Tisserand", "Élément 1"));
        var shortForm = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Directrice à l’AMM (2016-2018)", "Camille Tisserand", "Élément 2"));

        var roles = EcologieBiographyConnector.IdentifyDocumentedAcronyms([local, shortForm]).ToArray();

        Assert.Equal(local, roles[0]);
        Assert.Equal("Agence maritime des marais", roles[1].OrganizationName);
        Assert.Equal("AMM", roles[1].OrganizationAcronym);
        Assert.Equal(local.Locator, roles[1].OrganizationAcronymLocator);
        Assert.NotEqual(roles[0].OrganizationId, roles[1].OrganizationId);
        Assert.Equal(shortForm.Sector, roles[1].Sector);
    }

    [Fact]
    public void Keeps_an_acronym_unexpanded_when_the_notice_gives_two_definitions()
    {
        var first = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Chargée de mission à l’Agence maritime des marais (AMM) (2012-2016)", "Camille Tisserand", "Élément 1"));
        var second = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Responsable à l’Agence métropolitaine de mobilité (AMM) (2012-2016)", "Camille Tisserand", "Élément 2"));
        var shortForm = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Directrice à l’AMM (2016-2018)", "Camille Tisserand", "Élément 3"));

        Assert.Equal(shortForm, EcologieBiographyConnector.IdentifyDocumentedAcronyms([first, second, shortForm]).Last());
    }

    [Fact]
    public void Repeated_full_and_abbreviated_roles_keep_both_locations_and_the_definition()
    {
        var full = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Directrice à l’Agence maritime des marais (2016-2018)", "Camille Tisserand", "Élément 1"));
        var shortForm = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Directrice à l’AMM (2016-2018)", "Camille Tisserand", "Élément 2"));
        var definition = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Chargée de mission à l’Agence maritime des marais (AMM) de Port-Fleuri (2012-2016)", "Camille Tisserand", "Élément 3"));

        var roles = EcologieBiographyConnector.ConsolidateDocumentedRoles(
            EcologieBiographyConnector.IdentifyDocumentedAcronyms([full, shortForm, definition]));
        var merged = Assert.Single(roles, role => role.Id == full.Id);

        Assert.Equal("Élément 1\nÉlément 2", merged.Locator);
        Assert.Equal("AMM", merged.OrganizationAcronym);
        Assert.Equal(definition.Locator, merged.OrganizationAcronymLocator);
    }

    [Theory]
    [InlineData("Directrice chez l’entreprise Atelier des Dunes", "Directrice", "Atelier des Dunes", "unknown")]
    [InlineData("Collaboratrice du Fonds des estuaires", "Collaboratrice", "Fonds des estuaires", "unknown")]
    [InlineData("Vice-présidente du conseil départemental de Hautes-Rives", "Vice-présidente", "conseil départemental de Hautes-Rives", "public")]
    [InlineData("Maire de L’Isle-Verte", "Maire", "L’Isle-Verte", "public")]
    [InlineData("Chargée de mission au cabinet du ministre des Transports fluviaux", "Chargée de mission", "cabinet du ministre des Transports fluviaux", "public")]
    [InlineData("Chef du cabinet du ministre des Transports fluviaux", "Chef du cabinet", "cabinet du ministre des Transports fluviaux", "public")]
    [InlineData("Directrice des activités d’Outre-mer à l’AMD", "Directrice des activités d’Outre-mer", "AMD", "unknown")]
    [InlineData("Elle anime des émissions sur Radio des îles", "Anime des émissions", "Radio des îles", "unknown")]
    public void Reads_the_role_and_organization_printed_in_the_notice(string clause, string title, string name, string sector)
    {
        var position = Assert.Single(EcologieBiographyConnector.ReadPositions(
            clause + " (2012-2016)", "Camille Tisserand", "Parcours professionnel, élément 1"));

        Assert.Equal(title, position.Title);
        Assert.Equal(name, position.OrganizationName);
        Assert.Equal(sector, position.Sector);
        Assert.Equal("2012", position.StartsAt);
        Assert.Equal("2016", position.EndsAt);
    }

    [Theory]
    [InlineData("Conseillère spéciale du ministre, chargée des relations avec les élus")]
    [InlineData("Cheffe de cabinet et conseillère chargée de la synthèse budgétaire")]
    public void Reads_the_complete_title_with_one_explicit_cabinet(string title)
    {
        const string cabinet = "cabinet du ministre des Transports fluviaux";
        var position = Assert.Single(EcologieBiographyConnector.ReadPositions(
            $"2019, 18 novembre / 2020, 3 juillet : {title} au {cabinet} (Émile Balard).",
            "Camille Tisserand", "Parcours professionnel, élément 1"));

        Assert.Equal(title, position.Title);
        Assert.Equal(cabinet, position.OrganizationName);
        Assert.Equal("Cabinet ministériel", position.OrganizationType);
        Assert.Equal("2019-11-18", position.StartsAt);
        Assert.Equal("2020-07-03", position.EndsAt);
    }

    [Theory]
    [InlineData("Directrice chez l’entreprise Atelier des Dunes et chez Horizon Maritime")]
    [InlineData("Présidente de la Fondation des îles ou de l’Association des estuaires")]
    [InlineData("Chargée de mission pour une association")]
    [InlineData("Directrice du Numérique")]
    [InlineData("Membre de la direction générale de l’ARD, chargée du Pacifique et de l’Océan Indien")]
    [InlineData("Responsable de projet aux ministères de l’Industrie et des Finances")]
    [InlineData("Directrice de projet à La Rochelle")]
    [InlineData("Directrice chez Horizon et secrétaire chez Rivages")]
    [InlineData("Cheffe de cabinet et conseillère au cabinet du ministre des Ports et secrétaire de mairie")]
    [InlineData("Cheffe de cabinet de la ministre des Ports et conseillère au cabinet du ministre des Canaux")]
    [InlineData("Cheffe de cabinet et conseillère au cabinet du ministre des Ports et au cabinet de la ministre des Canaux")]
    [InlineData("Cheffe de cabinet et conseillère au cabinet du ministre des Ports et de l’Association des Canaux")]
    [InlineData("Conseillère spéciale du ministre, chargée des relations avec les élus et Louis Durand est conseiller au cabinet du ministre des Canaux")]
    [InlineData("Conseillère spéciale du ministre, chargée des relations avec les élus au cabinet du ministre des Canaux de 2008 à 2010")]
    [InlineData("Louis Durand est directeur chez Horizon (2010-2012) et secrétaire chez Rivages")]
    [InlineData("Louis de Saint-Rive est directeur chez Horizon (2010-2012) et secrétaire chez Rivages")]
    public void Ignores_ambiguous_or_unnamed_affiliations(string clause)
    {
        Assert.Empty(EcologieBiographyConnector.ReadPositions(
            clause + " (2012-2016)", "Camille Tisserand", "Parcours professionnel, élément 1"));
    }

    [Fact]
    public void Does_not_accept_a_coordinated_cabinet_title_without_a_period()
    {
        Assert.Empty(EcologieBiographyConnector.ReadPositions("Cheffe de cabinet et conseillère au cabinet du ministre des Ports",
            "Camille Tisserand", "Parcours professionnel, élément 1"));
    }

    [Fact]
    public void Identifies_the_same_documentary_cabinet_in_two_title_forms()
    {
        var advisor = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Conseillère au cabinet du ministre des Transports fluviaux (2012-2016)", "Camille Tisserand", "Élément 1"));
        var chief = Assert.Single(EcologieBiographyConnector.ReadPositions(
            "Cheffe de cabinet du ministre des Transports fluviaux (2016-2018)", "Camille Tisserand", "Élément 2"));

        Assert.Equal(advisor.OrganizationId, chief.OrganizationId);
        Assert.Equal("Cabinet ministériel", chief.OrganizationType);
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
