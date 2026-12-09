using System.Net;
using System.Xml.Linq;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class BercyBiographyConnectorTests
{
    [Fact]
    public async Task ReadsDocumentedEmployersAndUsesTheSameKeyForAnAttestedAbbreviation()
    {
        var connector = Connector(
            Notice(1, "Atelier des Études", Appointment("Atelier des Études")),
            Notice(2, "AE", Appointment("Atelier des études (AE)")),
            Notice(3, "Ministère des Territoires", Appointment("Ministère des Territoires")));

        var collection = await connector.ReadAsync(CancellationToken.None);
        Assert.Equal(3, collection.Profiles.Count);
        var positions = collection.Profiles.Select(profile => Assert.Single(profile.Positions)).ToArray();
        Assert.All(positions, position =>
        {
            Assert.Equal("nomination", position.Id);
            Assert.Equal("2025-01-03", position.StartsAt);
        });
        Assert.Equal("Atelier des Études", positions[0].OrganizationName);
        Assert.Equal("Atelier des études", positions[1].OrganizationName);
        Assert.Equal(positions[0].OrganizationId, positions[1].OrganizationId);
        Assert.Equal("unknown", positions[0].Sector);
        Assert.Equal("public", positions[2].Sector);
    }

    [Theory]
    [InlineData("AT", "<p>Alice Martin est nommée directrice générale de Atelier de la Transition à compter du 3 janvier 2025.</p>")]
    [InlineData("Paris", "<p>Alice Martin est nommée directrice générale de Atelier de la Transition (Paris) à compter du 3 janvier 2025.</p>")]
    [InlineData("Atelier de la Transition", "<p hidden>Alice Martin est nommée directrice générale de Atelier de la Transition à compter du 3 janvier 2025.</p>")]
    [InlineData("Atelier de la Transition", "<p>Alice Martin est nommée directrice générale de Atelier de la Transition.</p>")]
    [InlineData("Direction des estuaires et Institut des marais", "<p>Alice Martin est nommée directrice générale de Direction des estuaires et Institut des marais à compter du 3 janvier 2025.</p>")]
    [InlineData("ressources humaines", "<p>Alice Martin est nommée directrice générale de ressources humaines à compter du 3 janvier 2025.</p>")]
    [InlineData("Atelier de la Transition", "<p>Alice Martin est nommée directrice générale de Atelier de la Transition à compter du 3 janvier 2025. Alice Martin est nommée directrice générale de Atelier des Territoires à compter du 3 janvier 2025.</p>")]
    public async Task OmitsNoticesWithoutVisibleAndConsistentDatedEmployerEvidence(string heading, string editorial)
    {
        var connector = Connector(Notice(1, heading, editorial));

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OmitsANoticeWithConflictingAppointmentClausesForTheSameRole()
    {
        var connector = Connector(Notice(1, "Atelier de la Transition",
            Appointment("Atelier de la Transition") + Appointment("Atelier des Territoires")));

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AcceptsAShortLabelSpelledOutAsAnAdministrativeBodyInTheNotice()
    {
        var connector = Connector(Notice(1, "Archives", Appointment("Archives") +
            "<p>Le 1<sup>er</sup> mars, elle a rejoint la direction générale des Archives (DGA).</p>"));

        var collection = await connector.ReadAsync(CancellationToken.None);
        Assert.Equal("direction générale des Archives", Assert.Single(Assert.Single(collection.Profiles).Positions).OrganizationName);
    }

    private static BercyBiographyConnector Connector(params XElement[] notices)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var rss = new XElement("rss", new XElement("channel",
            new XElement(atom + "link", new XAttribute("rel", "self"),
                new XAttribute("href", BercyBiographyConnector.Index.AbsoluteUri)), notices));
        return new BercyBiographyConnector(new Feed(rss.ToString()), TimeProvider.System);
    }

    private static XElement Notice(int id, string employer, string editorial)
    {
        XNamespace content = "http://purl.org/rss/1.0/modules/content/";
        return new XElement("item",
            new XElement("category", "Nomination"),
            new XElement("category", "Communiqué de presse"),
            new XElement("guid", $"https://presse.economie.gouv.fr/?p={id}"),
            new XElement("link", $"https://presse.economie.gouv.fr/annonce-{id}/"),
            new XElement("title", $"Nomination de Alice Martin au poste de directrice générale de {employer}"),
            new XElement("pubDate", "Thu, 2 Jan 2025 09:00:00 +0100"),
            new XElement(content + "encoded", new XCData(editorial)));
    }

    private static string Appointment(string employer) =>
        $"<p>Alice Martin est nommée directrice générale de {employer} à compter du 3 janvier 2025.</p>";

    private sealed class Feed(string rss) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(rss, System.Text.Encoding.UTF8, "application/rss+xml")
            });
    }
}
