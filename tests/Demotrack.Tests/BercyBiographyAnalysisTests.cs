using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class BercyBiographyAnalysisTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";
    private const string Source = BercyBiographyConnector.Source;

    [PostgreSqlFact]
    public async Task PublishesOneCompleteEditionAndRespectsItsDocumentWithdrawals()
    {
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_bercy_analysis_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(default);
            await using var database = await dataSource.OpenConnectionAsync();
            var http = new Fixture();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration).AddSingleton(dataSource);
            CanonicalApi.RegisterServices(services, configuration);
            services.AddSingleton<IHttpClientFactory>(http);
            await using var app = services.BuildServiceProvider();
            var imports = app.GetRequiredService<CanonicalImports>();
            var projection = app.GetRequiredService<IdentityProjection>();
            var enrichment = app.GetRequiredService<CanonicalEnrichment>();
            var bercy = Assert.Single(app.GetServices<IEnrichmentProvider>(), candidate => candidate.Kind == Source);

            var connector = app.GetRequiredService<BercyBiographyConnector>();
            var (items, received) = await connector.CaptureAsync(default);
            var existing = items[0];
            var collectedAt = new DateTimeOffset(2025, 1, 4, 8, 0, 0, TimeSpan.Zero);
            var profile = BercyBiographyConnectorTests.HistoricalAppointment(existing, collectedAt,
                "atelier-des-etudes", "Atelier des Études");
            var snapshot = CanonicalBiographyObservations.Build(Source, new BiographyCollection([profile], received),
                collectedAt, BercyBiographyConnector.Producer, "Communiqués", BercyBiographyConnector.Index.AbsoluteUri, "", default);
            var appointment = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
            Assert.Equal(new DateOnly(2025, 1, 2), appointment.Evidence.ObservedOn);
            Assert.Equal(new DateOnly(2025, 1, 3), appointment.EffectiveFrom);
            Assert.Equal(collectedAt, appointment.Evidence.Document!.CollectedAt);
            var original = await app.GetRequiredService<SnapshotStore>().AcceptAsync(snapshot, default);
            Assert.Equal("accepted", original.Outcome);
            await ProjectAsync(original.BatchId!.Value, original.Revision);
            var prior = Assert.Single(await ProofsAsync());
            Assert.Equal(new Proof("biographies:position:bercy-nomination-1:nomination", "directrice générale",
                "RSS, item 1, content:encoded, Paragraphe de nomination du communiqué", "2025-01-03", existing.Sha256), prior);

            var pending = await imports.ImportAsync(Source, "", default);
            Assert.Equal("transfer-pending", pending.Outcome);
            Assert.Null(pending.BatchId);
            Assert.Equal(prior, Assert.Single(await ProofsAsync()));

            configuration["Canonical:MobilityReadingPilot:Region"] = "Global";
            configuration["Canonical:MobilityReadingPilot:ProjectId"] = "proj_bercy_fixture";
            configuration["OPENAI_API_KEY"] = "fixture";
            Approve(existing);
            Assert.Equal("transfer-pending", (await imports.ImportAsync(Source, "", default)).Outcome);
            Assert.Equal(prior, Assert.Single(await ProofsAsync()));
            Assert.Null(await RunAsync());
            Assert.Equal(0, http.Calls);

            foreach (var publication in items.Skip(1))
                Approve(publication);
            Assert.Equal("analysis-queued", (await imports.ImportAsync(Source, "", default)).Outcome);
            await app.GetRequiredService<CanonicalMaintenance>().WithdrawAsync(Source, "document",
                "permalink:" + BercyBiographyConnector.PermalinkKey(items[3].Url), default);
            http.UnadmittedPermalinkChanged = true;
            Approve((await connector.CaptureAsync(default)).Publications.Single(item => item.ExternalId == "4"));
            Assert.Equal("analysis-queued", (await imports.ImportAsync(Source, "", default)).Outcome);
            Assert.Equal("notice-recorded", await RunAsync());
            Assert.Equal("notice-recorded", await RunAsync());
            Assert.Equal(prior, Assert.Single(await ProofsAsync()));
            Assert.Equal("documented", await RunAsync());

            await ProjectCurrentAsync();
            var proofs = await ProofsAsync();
            Assert.Equal(2, proofs.Length);
            Assert.Contains(prior, proofs);
            Assert.Contains(proofs, proof => proof.Title == "Secrétaire générale" && proof.Locator.Contains("paragraphe 1"));
            Assert.Equal(3, http.Calls);
            Assert.Equal("unchanged", (await imports.ImportAsync(Source, "", default)).Outcome);
            Assert.Null(await RunAsync());

            await app.GetRequiredService<CanonicalMaintenance>().WithdrawAsync(Source, "document", items[1].Url, default);
            Assert.Equal(prior, Assert.Single(await ProofsAsync()));
            Assert.Equal(1, await database.QuerySingleAsync<int>("""
                SELECT count(*)::int FROM knowledge.document_analysis_attempt
                WHERE origin_kind = @source AND payload_redacted_at IS NOT NULL
                """, new { source = Source }));
            Assert.Equal("analysis-queued", (await imports.ImportAsync(Source, "", default)).Outcome);
            Assert.Equal("notice-recorded", await RunAsync());
            Assert.Equal("documented", await RunAsync());
            Assert.Equal(3, http.Calls);
            await ProjectCurrentAsync();
            Assert.Equal(prior, Assert.Single(await ProofsAsync()));

            Task<string?> RunAsync() => enrichment.RunOneAsync(bercy, EnrichmentExecution.Worker, default);

            void Approve(BercyBiographyConnector.Publication publication)
            {
                var prefix = "Canonical:BercyReading:Authorizations:" + publication.ExternalId;
                configuration[prefix + ":ApprovedSha256"] = publication.Sha256;
                configuration[prefix + ":TransferAuthorization"] = "Fixture du communiqué avec son titre et le paragraphe 1";
                configuration[prefix + ":Passages:0:Paragraph"] = "1";
                configuration[prefix + ":Passages:0:From"] = "0";
                configuration[prefix + ":Passages:0:To"] = publication.Paragraphs.Single().Text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            async Task ProjectAsync(Guid batchId, long revision)
            {
                var eventId = await database.QuerySingleAsync<Guid>(
                    "SELECT event_id FROM events.event_journal WHERE import_id = @batchId", new { batchId });
                await projection.ProjectAsync(new ObservationBatchAccepted(eventId, batchId, Source, revision,
                    ObservationBatchAccepted.CurrentVersion), default);
            }

            async Task ProjectCurrentAsync()
            {
                var actual = await database.QuerySingleAsync<(Guid BatchId, long Revision)>("""
                    SELECT batch.id, batch.revision FROM ingestion.batch AS batch
                    JOIN ingestion.source AS source ON (source.key,source.revision)=(batch.source,batch.revision)
                    WHERE source.key = @source
                    """, new { source = Source });
                await ProjectAsync(actual.BatchId, actual.Revision);
            }

            async Task<Proof[]> ProofsAsync() => (await database.QueryAsync<Proof>("""
                SELECT position.external_id AS ExternalId, position.title, position.locator,
                    position.effective_from::text AS EffectiveFrom, document.sha256
                FROM read_model.position AS position
                JOIN ingestion.observation_document AS linked ON linked.observation_id = position.observation_id
                JOIN ingestion.document AS document ON document.id = linked.document_id
                WHERE position.source = @source
                """, new { source = Source })).ToArray();
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private sealed record Proof(string ExternalId, string Title, string Locator, string? EffectiveFrom, string Sha256);

    private sealed class Fixture : HttpMessageHandler, IHttpClientFactory
    {
        private const string Existing = "Alice Martin est nommée directrice générale de Atelier des Études à compter du 3 janvier 2025.";
        private const string NewAppointment = "Zoé Petit est nommée secrétaire générale du ministère des Territoires à compter du 5 janvier 2025.";
        private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
        private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
        public int Calls { get; private set; }
        public bool UnadmittedPermalinkChanged { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri == BercyBiographyConnector.Index)
            {
                var feed = new XElement("rss", new XElement("channel",
                    new XElement(Atom + "link", new XAttribute("rel", "self"), new XAttribute("href", request.RequestUri.AbsoluteUri)),
                    Item("1", "Nomination de Alice Martin au poste de directrice générale de Atelier des Études", Existing),
                    Item("2", "Nomination de Zoé Petit au secrétariat général", NewAppointment),
                    Item("3", "Appel à candidatures", "Le ministère ouvre un appel à candidatures."),
                    Item("4", "Nomination au secrétariat", "Une nomination est annoncée.", UnadmittedPermalinkChanged ? "publication-4-modifiee" : null)));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request, Content = new StringContent(feed.ToString(), Encoding.UTF8, new MediaTypeHeaderValue("application/rss+xml"))
                };
            }

            Assert.Equal("api.openai.com", request.RequestUri!.Host);
            Calls++;
            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            using var input = JsonDocument.Parse(requestJson.RootElement.GetProperty("input").GetString()!);
            var id = input.RootElement.GetProperty("id").GetString();
            Assert.NotEqual("4", id);
            var existing = id == "1";
            var vacancy = id == "3";
            var result = JsonSerializer.Serialize(new
            {
                id, sha256 = input.RootElement.GetProperty("sha256").GetString(),
                classification = vacancy ? "vacancy" : "administrative",
                continuity = existing ? "retained" : "none",
                organization_changed = false,
                appointment = vacancy ? null : new
                {
                    given_name = existing ? "Alice" : "Zoé",
                    family_name = existing ? "Martin" : "Petit",
                    identity_proof = new { number = 0, excerpt = existing ? "Alice Martin" : "Zoé Petit" },
                    title = existing ? "directrice générale" : "Secrétaire générale",
                    organization = existing ? "Atelier des Études" : "ministère des Territoires",
                    organization_proof = new { number = 1, excerpt = existing ? "Atelier des Études" : "ministère des Territoires" },
                    decision_date = (string?)null,
                    effective_date = existing ? "2025-01-03" : "2025-01-05",
                    effective_date_proofs = new[] { new { number = 1, excerpt = existing ? "3 janvier 2025" : "5 janvier 2025" } },
                    proofs = new[] { new { number = 1, excerpt = existing ? Existing : NewAppointment } }
                }
            });
            var response = JsonSerializer.Serialize(new
            {
                id = "resp_fixture_" + id,
                status = "completed",
                output = new[]
                {
                    new { type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = result } } }
                },
                usage = new { input_tokens = 100, output_tokens = 25, input_tokens_details = new { cached_tokens = 0 } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }

        private static XElement Item(string id, string title, string paragraph, string? permalink = null) => new("item",
            new XElement("category", "Nomination"), new XElement("category", "Communiqué de presse"),
            new XElement("guid", "https://presse.economie.gouv.fr/?p=" + id),
            new XElement("link", $"https://presse.economie.gouv.fr/{permalink ?? "publication-" + id}/"), new XElement("title", title),
            new XElement("pubDate", "Thu, 2 Jan 2025 09:00:00 +0100"),
            new XElement(Content + "encoded", new XCData($"<p>{paragraph}</p>")));
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }
}
