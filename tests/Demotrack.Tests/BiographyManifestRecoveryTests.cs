using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class BiographyManifestRecoveryTests
{
    [PostgreSqlFact]
    public Task ManualManifestResumesThroughAdapterWithoutOriginalFile() => WithDatabase(async (database, db) =>
    {
        await using var scenario = await Scenario.StartAsync(database);
        Assert.Equal("analysis-queued", (await scenario.ImportAsync())!.Outcome);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_biography_manifest"));
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation"));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = 'biographies'"));
        File.Delete(scenario.Path);
        Assert.Equal("analysis-queued", (await BiographyNotices.ResumeManifestAsync(scenario.Services, default))!.Outcome);
        Assert.Equal(2, scenario.Pages.ProfileReads);

        var adapter = SourceCatalog.Get(BiographyConnector.Source);
        scenario.Clock.Now = scenario.Clock.Now.AddHours(1);
        Assert.Equal("analysis-queued", (await adapter.Collect!(scenario.Services, scenario.App.Configuration, scenario.Clock.Now, default)).Outcome);
        Assert.Equal(3, scenario.Pages.ProfileReads);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_biography_manifest"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        // Drain the local provider double and resume without enabling default collection.
        var batches = BodaccAdministration.BatchSource(database, scenario.App.Configuration);
        var extraction = scenario.Services.GetRequiredService<DocumentExtraction>();
        while (await BatchReplies.DrainAsync(database, scenario.Luna, batches))
            await batches.Resume(extraction, default);
        scenario.Clock.Now = scenario.Clock.Now.AddHours(1);
        Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(scenario.App.Configuration),
            scheduled => scheduled.Source == BiographyConnector.Source);
        var recovery = EnrichmentCatalog.Scheduled(scenario.App.Configuration).Single(job => job.Kind == "biography-manifest");
        Assert.Equal("accepted", await recovery.Run(scenario.Services, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_biography_manifest"));
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = 'biographies'"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.biography_attachment"));
        Assert.Equal(3, scenario.Provider.Calls);
        Assert.Equal(4, scenario.Pages.ProfileReads);
        Assert.Null(await BiographyNotices.ResumeManifestAsync(scenario.Services, default));
    });

    [PostgreSqlFact]
    public Task WithdrawalRemovesPendingManifestWithoutFetchingItAgain() => WithDatabase(async (database, db) =>
    {
        await using var scenario = await Scenario.StartAsync(database);
        Assert.Equal("analysis-queued", (await scenario.ImportAsync())!.Outcome);
        await new SnapshotStore(database).WithdrawAsync(BiographyConnector.Source, "document", scenario.Notice.Url.AbsoluteUri, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_biography_manifest"));
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = 'biographies'"));
        scenario.Clock.Now = scenario.Clock.Now.AddHours(1);
        Assert.Null(await BiographyNotices.ResumeManifestAsync(scenario.Services, default));
        Assert.Equal(2, scenario.Pages.ProfileReads);
        Assert.Equal(0, scenario.Provider.Calls);
    });

    [PostgreSqlFact]
    public Task ReplacedProfileDoesNotResumeAnOlderSelection() => WithDatabase(async (database, db) =>
    {
        await using var scenario = await Scenario.StartAsync(database);
        Assert.Equal("analysis-queued", (await scenario.ImportAsync())!.Outcome);
        scenario.Pages.Changed = true;
        scenario.Clock.Now = scenario.Clock.Now.AddHours(1);
        Assert.Equal("unchanged", (await BiographyNotices.ResumeManifestAsync(scenario.Services, default))!.Outcome);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_biography_manifest"));
        Assert.Equal(1, scenario.Pages.BodaccReads);
        Assert.Equal(0, scenario.Provider.Calls);
    });

    private sealed class Scenario(WebApplication app, BiographyNotice notice, string path, CollectionClock clock,
        Pages pages, BatchReplies provider, HttpClient http, LunaResponses luna) : IAsyncDisposable
    {
        internal WebApplication App => app;
        internal IServiceProvider Services => app.Services;
        internal BiographyNotice Notice => notice;
        internal string Path => path;
        internal CollectionClock Clock => clock;
        internal Pages Pages => pages;
        internal BatchReplies Provider => provider;
        internal LunaResponses Luna => luna;

        internal Task<SnapshotResult?> ImportAsync() => SourceCatalog.Get(BiographyConnector.Source).Import!(
            Services, new(Path, null, null, null), default);

        internal static async Task<Scenario> StartAsync(NpgsqlDataSource database)
        {
            var actual = (await BiographyConnector.LoadManifestAsync(System.IO.Path.Combine(AppContext.BaseDirectory,
                BiographyConnector.DefaultManifestPath), default)).Single(n => n.Id == "lescure-roland");
            var custom = actual with
            {
                Positions = [actual.Positions[0] with { Locator = "Sélection personnalisée" },
                    actual.Positions.First(p => p.Sector == "public")]
            };
            var other = custom with
            {
                Id = "notice-fictive",
                GivenName = "Camille",
                FamilyName = "Exemple",
                Url = new("https://presse.economie.gouv.fr/notice-fictive/")
            };
            var path = System.IO.Path.GetTempFileName();
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new[] { custom, other }, JsonSerializerOptions.Web));

            var proof = (await BiographyBodaccEvidence.ReadManifestAsync(default)).Values.Single(p => p.NoticeId == actual.Id);
            var office = JsonSerializer.SerializeToElement(new
            {
                numeroVoie = "1",
                typeVoie = "rue",
                nomVoie = "des Ateliers",
                codePostal = "75001",
                ville = "Paris"
            });
            BodaccNotice Record(BodaccReference reference, string? administration) => new(reference.Id, reference.PublishedAt,
                "annonce", "modification", [reference.Siren], JsonSerializer.Serialize(new BodaccPeople(new("pm", reference.Name,
                    null, new(reference.Siren), reference.LegalForm, administration, office))), null);
            var primary = proof.Primary!;
            var supporting = proof.Supporting!;
            var holder = primary.Name;
            var representative = "LESCURE, Roland";
            var role = proof.RepresentationRole!;
            var excerpt = $"{role} {holder} représentée par {representative}";
            var initial = Record(primary, null);
            var evidence = Record(supporting, excerpt);
            var provider = new BatchReplies(
                JsonSerializer.Serialize(new RawFact("Représentation", [new(1, excerpt)])),
                JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = holder, fonction = role, representant = representative }),
                JsonSerializer.Serialize(new
                {
                    n = 1,
                    titulaire = holder,
                    fonction = role,
                    representant = representative,
                    nature = "exercice",
                    organisme = (string?)null,
                    debut = (string?)null,
                    fin = (string?)null,
                    affirmee = true,
                    seule = true,
                    preuves = new[] { new RawCitation(1, excerpt) }
                }));
            var pages = new Pages([custom, other], initial, evidence);
            var http = new HttpClient(provider);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var clock = new CollectionClock(new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(database);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<IHttpClientFactory>(pages);
            builder.Services.AddSingleton(new SnapshotStore(database));
            builder.Services.AddSingleton(new DocumentExtraction(database, luna));
            BiographyNotices.Register(builder.Services);
            builder.Configuration["Sync:Sources:biographies"] = null;
            builder.Configuration["Sync:Sources:bodacc"] = "true";
            builder.Configuration["Canonical:DocumentAnalysis:Region"] = "Global";
            builder.Configuration["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            const string grant = BodaccAdministration.Authorizations + ":0:";
            builder.Configuration[grant + "Reference"] = "qualification";
            builder.Configuration[grant + "MayUpload"] = "true";
            builder.Configuration[grant + "Id"] = evidence.Id;
            builder.Configuration[grant + "Sha256"] = BodaccAdministration.Fingerprint(evidence);
            builder.Configuration[grant + "Destination"] = luna.Destination;
            return new(builder.Build(), custom, path, clock, pages, provider, http, luna);
        }

        public async ValueTask DisposeAsync()
        {
            File.Delete(path);
            await app.DisposeAsync();
            http.Dispose();
            pages.Dispose();
        }
    }

    private sealed class CollectionClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Pages(BiographyNotice[] notices, BodaccNotice primary, BodaccNotice supporting) :
        HttpMessageHandler, IHttpClientFactory
    {
        internal int ProfileReads { get; private set; }
        internal int BodaccReads { get; private set; }
        internal bool Changed { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string content;
            string type;
            if (notices.SingleOrDefault(n => n.Url == request.RequestUri) is { } notice)
            {
                ProfileReads++;
                content = $"""
                    <meta property="article:published_time" content="{notice.PublishedAt}T00:00:00+00:00">
                    <meta property="article:modified_time" content="{notice.UpdatedAt}T00:00:00+00:00">
                    <h1>{notice.GivenName} {notice.FamilyName}</h1>
                    <main>{string.Concat(notice.Positions.Select(p => $"<p>{string.Join(" ", p.Evidence)}</p>"))}</main>
                    """;
                if (Changed)
                    content += "<!-- nouvelle édition -->";
                type = "text/html";
            }
            else if (request.RequestUri?.Host == "bodacc-datadila.opendatasoft.com")
            {
                BodaccReads++;
                var correction = Uri.UnescapeDataString(request.RequestUri.Query).Contains("typeavis in ('annulation','rectificatif')", StringComparison.Ordinal);
                content = JsonSerializer.Serialize(new { total_count = correction ? 0 : 2, results = correction ? [] : new[] { primary, supporting } });
                type = "application/json";
            }
            else
                throw new InvalidOperationException("Requête inattendue vers le transport fictif.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(content, Encoding.UTF8, type)
            });
        }
    }
}
