using System.Net;
using System.Xml.Linq;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class BercyBiographyConnectorTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [Fact]
    public async Task CapturesOfficialNoticeOutsideTheLegacyHeadingWithOriginalParagraphNumbers()
    {
        var notice = Notice(1, "Archives", """
            <p><strong>Le ministère annonce la composition du conseil.</strong></p>
            <div hidden><p>Texte masqué.</p></div>
            <p style="margin: 0cm 0cm 8pt; text-align: left">Alice Martin rejoint le conseil d’orientation le 1<sup>er</sup> mars.</p>
            <p><u>Conseil scientifique</u><br>Renouvellement<img src="/portrait.jpg" alt="Portrait">Entrée en fonction<a href="mailto:contact@example.com">Contact presse</a>Calendrier</p>
            <p style="margin: auto 0">Texte de présentation exclu.</p>
            <p>Paragraphe avec <small>un élément hors liste</small>.</p>
            """);
        notice.Element("title")!.Value = "Conseil d’orientation &amp; nouvelles nominations";
        var unrelated = Notice(2, "Archives", Appointment("Archives"));
        unrelated.Elements("category").First().Value = "Actualité";
        var connector = Connector(notice, unrelated);

        var (publications, received) = await connector.CaptureAsync(CancellationToken.None);

        Assert.Equal(2, received);
        var publication = Assert.Single(publications);
        Assert.Equal("1", publication.ExternalId);
        Assert.Equal("https://presse.economie.gouv.fr/annonce-1/", publication.Url);
        Assert.Equal("Conseil d'orientation & nouvelles nominations", publication.Title);
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 9, 0, 0, TimeSpan.FromHours(1)), publication.PublishedAt);
        Assert.Matches("^[0-9a-f]{64}$", publication.Sha256);
        Assert.Equal([
            new BercyBiographyConnector.Paragraph(1, "Le ministère annonce la composition du conseil."),
            new BercyBiographyConnector.Paragraph(3, "Alice Martin rejoint le conseil d'orientation le 1er mars."),
            new BercyBiographyConnector.Paragraph(4, "Conseil scientifique\nRenouvellement\nEntrée en fonction\nCalendrier")
        ], publication.Paragraphs);
        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadAsync(CancellationToken.None));
    }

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
    [InlineData("Atelier de la Transition", "<p style='margin: 0cm 0cm 8pt'>Alice Martin est nommée directrice générale de Atelier de la Transition à compter du 3 janvier 2025.</p>")]
    [InlineData("Atelier de la Transition", "<p><u>Alice Martin</u> est nommée directrice générale de Atelier de la Transition à compter du 3 janvier 2025.<br><a href='/contact/'>Contact</a></p>")]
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

    [PostgreSqlFact]
    public async Task FormerEmployerWithdrawalFollowsOnlyTheCorrectedAppointment()
    {
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_bercy_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var snapshots = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var source = BercyBiographyConnector.Source;
            var collectedAt = DateTimeOffset.UtcNow;
            ObservationSnapshot Snapshot(BiographyCollection collection)
            {
                collectedAt = collectedAt.AddSeconds(1);
                return CanonicalBiographyObservations.Build(source, collection, collectedAt, BercyBiographyConnector.Producer,
                    "Communiqués", BercyBiographyConnector.Index.AbsoluteUri, "", token);
            }
            async Task AcceptAndProject(ObservationSnapshot snapshot)
            {
                var accepted = await snapshots.AcceptAsync(snapshot, token);
                Assert.Equal("accepted", accepted.Outcome);
                var eventId = await connection.QuerySingleAsync<Guid>(
                    "SELECT event_id FROM events.event_journal WHERE import_id = @BatchId", new { accepted.BatchId });
                await projection.ProjectAsync(new ObservationBatchAccepted(eventId, accepted.BatchId!.Value, source,
                    accepted.Revision, ObservationBatchAccepted.CurrentVersion), token);
            }
            Task<IEnumerable<string>> PublicPositions() => connection.QueryAsync<string>(
                "SELECT title FROM read_model.position WHERE source = @source ORDER BY title", new { source });
            Task<IEnumerable<string>> PublicEmployers() => connection.QueryAsync<string>(
                "SELECT display_name FROM read_model.identity WHERE source = @source AND kind = 'organization'", new { source });

            var original = Snapshot(await Connector(Notice(1, "Atelier des Études", Appointment("Atelier des Études"))).ReadAsync(token));
            await AcceptAndProject(original);
            var formerKey = Assert.Single(original.Observations.OfType<OrganizationObservation>()).SourceEntityId;
            var corrected = await Connector(Notice(1, "Atelier du Littoral", Appointment("Atelier du Littoral"))).ReadAsync(token);
            await AcceptAndProject(Snapshot(corrected));
            Assert.Single(await PublicPositions());
            Assert.Equal("Atelier du Littoral", Assert.Single(await PublicEmployers()));

            await connection.ExecuteAsync("INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@source, 'observation', @formerKey)",
                new { source, formerKey });
            Assert.Empty(await PublicPositions());
            Assert.Empty(await PublicEmployers());

            var profile = Assert.Single(corrected.Profiles);
            var appointment = Assert.Single(profile.Positions);
            const string secondTitle = "Direction des études";
            const string thirdTitle = "Conseil scientifique";
            var second = appointment with { Id = "direction-etudes", Title = secondTitle };
            var third = appointment with { Id = "conseil", Title = thirdTitle, OrganizationId = "observatoire", OrganizationName = "Observatoire" };
            await AcceptAndProject(Snapshot(corrected with { Profiles = [profile with { Positions = [appointment, second, third] }] }));
            Assert.Equal([thirdTitle, secondTitle], await PublicPositions());
            Assert.Contains("Atelier du Littoral", await PublicEmployers());
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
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

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }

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
