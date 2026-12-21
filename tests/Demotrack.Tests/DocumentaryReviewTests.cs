using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DocumentaryReviewTests
{
    private const string NoticeUrl = "https://example.test/notice";
    private const string ClaimA = "Q123$aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string ClaimB = "Q123$bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private static readonly DateOnly Observed = new(2025, 2, 1);

    [PostgreSqlFact]
    public async Task AdministrativePiecesStayPrivateAcrossCorrectionsAndWithdrawals()
    {
        foreach (var withdrawFirst in new[] { false, true })
            await WithDatabase(async (dataSource, db) =>
            {
                using var provider = new EntityProvider();
                await using var services = DocumentaryServices(dataSource, provider, TimeProvider.System);
                var connector = services.GetRequiredService<CadaConnector>();
                var importer = services.GetRequiredService<DocumentaryReviewImport>();
                var store = new SnapshotStore(dataSource);
                var projection = new IdentityProjection(dataSource);
                var folder = Directory.CreateTempSubdirectory();
                var manifest = Path.Combine(folder.FullName, "manifest.json");
                var piece = Path.Combine(folder.FullName, "local.txt");
                try
                {
                    await File.WriteAllTextAsync(piece, "Document de qualification");
                    var sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(piece)));
                    async Task WriteManifest(string role, string hash, string origin = "cada_communication", string reference = "reference-A") =>
                        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new
                        {
                            origin,
                            kind = "organisation_chart",
                            producer = "Administration de test",
                            reference,
                            title = "Organigramme",
                            communicatedAt = "2025-02",
                            publishedAt = "2025",
                            updatedAt = "2025-01",
                            reuseTerms = "Revue interne autorisée",
                            sha256 = hash,
                            locator = "page 1",
                            assertions = new[]
                            {
                                new { reference = "first", role, organization = "Service A", givenName = "Camille", familyName = "Exemple", locator = "page 1 ligne 1", startsAt = "2024" },
                                new { reference = "second", role = "Conseil", organization = "Service B", givenName = "Noa", familyName = "Exemple", locator = "page 1 ligne 2", startsAt = "2024-06" }
                            }
                        }));
                    await WriteManifest("Direction", new string('a', 64));
                    await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportCadaAsync(manifest, piece, default));
                    Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));

                    await WriteManifest("Direction", sha);
                    var submission = await connector.ReadAsync(manifest, piece, default);
                    var assertion = submission.Assertions[0].Id;
                    if (withdrawFirst)
                        await store.WithdrawAsync("cada", "observation", assertion, default);
                    var first = (await CanonicalHost.ImportAsync(services, "cada", default, manifestPath: manifest, documentPath: piece))!;
                    Assert.Equal("accepted", first.Outcome);
                    await db.ExecuteAsync("""
                        DELETE FROM events.outbox USING events.event_journal j
                        WHERE events.outbox.event_id = j.event_id AND j.import_id = @BatchId;
                        DELETE FROM events.event_journal WHERE import_id = @BatchId;
                        """, new { first.BatchId });
                    Assert.Equal("unchanged", (await CanonicalHost.ImportAsync(services, "cada", default,
                        manifestPath: manifest, documentPath: piece))?.Outcome);
                    Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                        SELECT count(*) FROM events.event_journal JOIN events.outbox USING (event_id)
                        WHERE import_id = @BatchId
                        """, new { first.BatchId }));
                    await Project(projection, "cada", first);
                    if (!withdrawFirst)
                        await store.WithdrawAsync("cada", "observation", assertion, default);
                    Assert.Equal(2, await ReviewCount(db, "cada"));
                    Assert.Equal(("cada_communication", "2025-02", "2025"), await db.QuerySingleAsync<(string, string, string)>("""
                        SELECT detail.origin, detail.communicated_at, detail.published_at
                        FROM ingestion.current_documentary_review AS review
                        JOIN ingestion.administrative_document_observation AS detail ON detail.observation_id = review.id
                        """));
                    Assert.Equal("2024-06", await db.QuerySingleAsync<string>("""
                        SELECT detail.starts_at FROM ingestion.current_documentary_review AS review
                        JOIN ingestion.administrative_assertion_observation AS detail ON detail.observation_id = review.id
                        """));

                    await WriteManifest("Direction adjointe", sha);
                    await Project(projection, "cada", await importer.ImportCadaAsync(manifest, piece, default));
                    await File.WriteAllTextAsync(piece, "Document de qualification corrigé");
                    var correctedSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(piece)));
                    await WriteManifest("Direction adjointe", correctedSha);
                    await Project(projection, "cada", await importer.ImportCadaAsync(manifest, piece, default));
                    Assert.Equal(2, await ReviewCount(db, "cada"));
                    await File.WriteAllTextAsync(piece, "Document de qualification");
                    await WriteManifest("Direction", sha);
                    await Project(projection, "cada", await importer.ImportCadaAsync(manifest, piece, default));
                    Assert.Equal("unchanged", (await importer.ImportCadaAsync(manifest, piece, default)).Outcome);
                    Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch WHERE source = 'cada'"));
                    Assert.False(await db.QuerySingleAsync<bool>("""
                        SELECT EXISTS (
                            SELECT FROM ingestion.administrative_assertion_observation WHERE given_name = 'Camille'
                            UNION ALL SELECT FROM ingestion.observation
                            WHERE kind = 'administrative_assertion' AND external_id = @assertion AND locator <> 'Retiré'
                        )
                        """, new { assertion }));
                    Assert.Equal(2, await ReviewCount(db, "cada"));

                    await WriteManifest("Direction", sha, origin: "official_publication", reference: "reference-B");
                    var second = await connector.ReadAsync(manifest, piece, default);
                    // A distinct document is still admitted when another piece was withdrawn.
                    await Project(projection, "cada", await importer.ImportCadaAsync(manifest, piece, default));
                    Assert.Equal(5, await ReviewCount(db, "cada"));
                    await AssertPrivate(db, "cada");
                    await AssertPrivateProof(dataSource, db, "cada");
                    await store.WithdrawAsync("cada", "document", submission.CollectionId, default);
                    Assert.Equal(3, await ReviewCount(db, "cada"));
                    Assert.True(await projection.RebuildAsync("cada", default));
                    await WriteManifest("Direction", sha);
                    Assert.Equal("withdrawn", (await importer.ImportCadaAsync(manifest, piece, default)).Outcome);
                    Assert.Equal(3, await ReviewCount(db, "cada"));
                    await store.WithdrawAsync("cada", "document", second.Document.Id, default);
                    Assert.True(await projection.RebuildAsync("cada", default));
                    Assert.Equal(0, await ReviewCount(db, "cada"));
                    await WriteManifest("Direction", sha, reference: "reference-C");
                    var withdrawn = await connector.ReadAsync(manifest, piece, default);
                    await store.WithdrawAsync("cada", "document", withdrawn.Document.Id, default);
                    Assert.Equal("withdrawn", (await importer.ImportCadaAsync(manifest, piece, default)).Outcome);
                    Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                        "SELECT count(*) FROM ingestion.administrative_assertion_observation"));
                    await store.WithdrawAsync("cada", "document", sha, default);
                    await WriteManifest("Direction", sha, reference: "reference-D");
                    Assert.Equal("withdrawn", (await importer.ImportCadaAsync(manifest, piece, default)).Outcome);
                    await AssertPrivate(db, "cada");
                }
                finally { folder.Delete(recursive: true); }
            });
    }

    [PostgreSqlFact]
    public async Task WikidataVersionsAndMissingEntitiesRequireCurrentOfficialNotice()
    {
        foreach (var withdrawFirst in new[] { false, true })
            await WithDatabase(async (dataSource, db) =>
            {
                using var provider = new EntityProvider();
                var clock = new CollectionClock();
                await using var services = DocumentaryServices(dataSource, provider, clock);
                var importer = services.GetRequiredService<DocumentaryReviewImport>();
                var store = new SnapshotStore(dataSource);
                var projection = new IdentityProjection(dataSource);
                await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportWikidataAsync(default));
                Assert.Equal(0, provider.Calls);
                await Project(projection, "biographies", await store.AcceptAsync(Notice(), default));
                if (withdrawFirst)
                    await store.WithdrawAsync("wikidata", "observation", ClaimA, default);
                async Task<SnapshotResult> Import() => Assert.Single(await importer.ImportWikidataAsync(default));
                await Project(projection, "wikidata", await Import());
                if (!withdrawFirst)
                    await store.WithdrawAsync("wikidata", "observation", ClaimA, default);
                Assert.Equal(1, await ReviewCount(db, "wikidata"));
                Assert.Equal(("P39", "Q42", "2020", "year", 10L), await db.QuerySingleAsync<(string, string, string, string, long)>("""
                    SELECT claim.property, claim.value_qid, claim.starts_at->0->>'value', claim.starts_at->0->>'precision', review.provider_revision
                    FROM ingestion.current_documentary_review AS review
                    JOIN ingestion.wikidata_claim_observation AS claim ON claim.observation_id = review.id
                    """));
                await AssertPrivate(db, "wikidata");
                await AssertPrivateProof(dataSource, db, "wikidata");
                Assert.Equal("unchanged", (await CanonicalHost.ImportAsync(services, "wikidata", default))?.Outcome);
                var schedule = Assert.Single(CanonicalWorker.EnabledSchedules(Configuration()), item => item.Source == "wikidata");
                var worker = new CanonicalWorker.SnapshotCollection([schedule], services, dataSource, clock,
                    services.GetRequiredService<ILogger<CanonicalWorker.SnapshotCollection>>());
                var callsBeforeSchedule = provider.Calls;
                Assert.Equal(TimeSpan.FromDays(7), await worker.RunOnceAsync(schedule, default));
                Assert.Equal(callsBeforeSchedule, provider.Calls);
                clock.Advance(TimeSpan.FromDays(6));
                Assert.Equal(TimeSpan.FromDays(1), await worker.RunOnceAsync(schedule, default));
                Assert.Equal(callsBeforeSchedule, provider.Calls);
                clock.Advance(TimeSpan.FromDays(1));
                Assert.Equal(TimeSpan.FromDays(7), await worker.RunOnceAsync(schedule, default));
                Assert.Equal(callsBeforeSchedule + 1, provider.Calls);
                Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch WHERE source = 'wikidata'"));
                provider.Revision = 9;
                Assert.Equal("superseded", (await Import()).Outcome);
                provider.Revision = 10;
                provider.Missing = true;
                await Project(projection, "wikidata", await Import());
                Assert.Equal(0, await ReviewCount(db, "wikidata"));
                provider.Missing = false;
                await Project(projection, "wikidata", await Import());
                Assert.Equal(1, await ReviewCount(db, "wikidata"));
                Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch WHERE source = 'wikidata'"));
                await store.WithdrawAsync("wikidata", "document", "https://www.wikidata.org/w/index.php?oldid=11", default);
                provider.Revision = 11;
                Assert.Equal("withdrawn", (await Import()).Outcome);
                Assert.Equal(1, await ReviewCount(db, "wikidata"));
                if (!withdrawFirst)
                {
                    await store.WithdrawAsync("wikidata", "document", "https://www.wikidata.org/w/index.php?oldid=10", default);
                    Assert.Equal(0, await ReviewCount(db, "wikidata"));
                    Assert.Equal("withdrawn", (await Import()).Outcome);
                    provider.Revision = 12;
                    await Project(projection, "wikidata", await Import());
                    Assert.Equal(1, await ReviewCount(db, "wikidata"));
                }
                await store.WithdrawAsync("biographies", "document", NoticeUrl, default);
                Assert.Equal(0, await ReviewCount(db, "wikidata"));
                var calls = provider.Calls;
                await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportWikidataAsync(default));
                Assert.Equal(calls, provider.Calls);
                Assert.True(await projection.RebuildAsync("wikidata", default));
                Assert.Equal(0, await ReviewCount(db, "wikidata"));
                await AssertPrivate(db, "wikidata");
            });
    }

    [PostgreSqlFact]
    public Task ADelayedVersionCannotReopenANewerMissingResponse() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new EntityProvider();
        var clock = new CollectionClock();
        await using var services = DocumentaryServices(dataSource, provider, clock);
        var importer = services.GetRequiredService<DocumentaryReviewImport>();
        var projector = new IdentityProjection(dataSource);
        await Project(projector, "biographies", await new SnapshotStore(dataSource).AcceptAsync(Notice(), default));
        async Task<SnapshotResult> Import() => Assert.Single(await importer.ImportWikidataAsync(default));
        await Project(projector, "wikidata", await Import());
        clock.Advance(TimeSpan.FromMinutes(2));
        provider.Missing = true;
        await Project(projector, "wikidata", await Import());

        provider.Missing = false;
        provider.Revision++;
        clock.Advance(TimeSpan.FromMinutes(-1));
        Assert.Equal("superseded", (await Import()).Outcome);
        Assert.Equal(0, await ReviewCount(db, "wikidata"));
        clock.Advance(TimeSpan.FromMinutes(2));
        await Project(projector, "wikidata", await Import());
        Assert.Equal(2, await ReviewCount(db, "wikidata"));
    });

    [PostgreSqlFact]
    public Task AWithdrawnCopyCannotInvalidateAnotherCopyOfTheSameRevision() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new EntityProvider();
        var clock = new CollectionClock();
        await using var services = DocumentaryServices(dataSource, provider, clock);
        var importer = services.GetRequiredService<DocumentaryReviewImport>();
        var projector = new IdentityProjection(dataSource);
        var store = new SnapshotStore(dataSource);
        await Project(projector, "biographies", await store.AcceptAsync(Notice(), default));
        await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));

        provider.Value = "Q43";
        var connector = services.GetRequiredService<WikidataConnector>();
        var (copies, _) = await connector.ReadAsync([new("test", "Q123", NoticeUrl)], default);
        await store.WithdrawAsync("wikidata", "document", Assert.Single(copies).Document.Id, default);
        Assert.Equal("withdrawn", Assert.Single(await importer.ImportWikidataAsync(default)).Outcome);
        Assert.Equal(2, await ReviewCount(db, "wikidata"));

        // A later withdrawal may instead remove the first copy. The surviving
        // copy was collected earlier, but has the same provider revision.
        var original = await db.QuerySingleAsync<string>("SELECT external_id FROM ingestion.document WHERE source = 'wikidata'");
        provider.Value = "Q44";
        clock.Advance(TimeSpan.FromMinutes(-1));
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportWikidataAsync(default));
        Assert.Equal(0, await ReviewCount(db, "wikidata"));
        await store.WithdrawAsync("wikidata", "document", original, default);
        await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));
        Assert.Equal(2, await ReviewCount(db, "wikidata"));
    });

    [PostgreSqlFact]
    public Task TheProviderRevisionPrecedesNetworkDeliveryTime() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new EntityProvider();
        var clock = new CollectionClock();
        await using var services = DocumentaryServices(dataSource, provider, clock);
        var importer = services.GetRequiredService<DocumentaryReviewImport>();
        var projector = new IdentityProjection(dataSource);
        await Project(projector, "biographies", await new SnapshotStore(dataSource).AcceptAsync(Notice(), default));

        await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));
        clock.Advance(TimeSpan.FromMinutes(-1));
        provider.Revision++;
        await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));
        Assert.Equal(11, await db.QuerySingleAsync<long>(
            "SELECT DISTINCT provider_revision FROM ingestion.current_documentary_review WHERE source = 'wikidata'"));
    });

    [PostgreSqlFact]
    public async Task ContradictoryCopiesOfOneRevisionSuspendOnlyThatRevision()
    {
        foreach (var (first, other) in new[] { ("Q42", "Q43"), ("Q43", "Q42") })
            await WithDatabase(async (dataSource, db) =>
            {
                using var provider = new EntityProvider { Value = first };
                await using var services = DocumentaryServices(dataSource, provider, new CollectionClock());
                var importer = services.GetRequiredService<DocumentaryReviewImport>();
                var projector = new IdentityProjection(dataSource);
                await Project(projector, "biographies", await new SnapshotStore(dataSource).AcceptAsync(Notice(), default));
                await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));

                provider.Value = other;
                await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportWikidataAsync(default));
                Assert.Equal(0, await ReviewCount(db, "wikidata"));
                provider.Value = first;
                await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportWikidataAsync(default));
                provider.Revision++;
                await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));
                Assert.Equal(2, await ReviewCount(db, "wikidata"));
            });
    }

    [PostgreSqlFact]
    public Task AnOfficialNoticeFromAnotherAdapterCanBeWithdrawnIndependently() =>
        WithDatabase(async (dataSource, db) =>
        {
            using var provider = new EntityProvider();
            await using var services = DocumentaryServices(dataSource, provider, new CollectionClock());
            var importer = services.GetRequiredService<DocumentaryReviewImport>();
            var configuration = services.GetRequiredService<IConfiguration>();
            configuration["Wikidata:Selections:0:NoticeSource"] = "fixture-notice";
            configuration["Wikidata:Selections:0:NoticePersonKey"] = "holder-1";
            var projector = new IdentityProjection(dataSource);
            var store = new SnapshotStore(dataSource);
            await db.ExecuteAsync("INSERT INTO ingestion.source (key) VALUES ('fixture-notice')");
            var notice = Notice("fixture-notice", "holder-1");
            await Project(projector, notice.Source, await store.AcceptAsync(notice, default));
            await Project(projector, "wikidata", Assert.Single(await importer.ImportWikidataAsync(default)));
            Assert.Equal(2, await ReviewCount(db, "wikidata"));
            await store.WithdrawAsync(notice.Source, "document", NoticeUrl, default);
            Assert.Equal(0, await ReviewCount(db, "wikidata"));
            await AssertPrivate(db, "wikidata");
        });

    [Fact]
    public async Task DocumentarySourcesUseExplicitActivation()
    {
        var defaults = new ConfigurationBuilder().Build();
        Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(defaults), schedule => schedule.Source is "wikidata" or "cada");
        var schedules = CanonicalWorker.EnabledSchedules(Configuration());
        Assert.DoesNotContain(schedules, schedule => schedule.Source == "cada");
        Assert.Equal(TimeSpan.FromDays(7), Assert.Single(schedules, schedule => schedule.Source == "wikidata").Interval);
        Assert.True(SourceCatalog.SupportsImport("cada"));
        Assert.True(SourceCatalog.SupportsImport("wikidata"));
        using var provider = new EntityProvider();
        var disabled = new WikidataConnector(provider, TimeProvider.System, defaults);
        await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.ReadAsync([new("test", "Q123", NoticeUrl)], default));
        Assert.Equal(0, provider.Calls);
    }

    private static ServiceProvider DocumentaryServices(NpgsqlDataSource dataSource, IHttpClientFactory provider, TimeProvider clock)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(Configuration()).AddSingleton<TimeProvider>(clock)
            .AddSingleton<JournalRecovery>().AddSingleton(DocumentaryReviewImport.CadaJournal)
            .AddSingleton(DocumentaryReviewImport.WikidataJournal);
        CanonicalHost.RegisterImports(services, ["cada", "wikidata"]);
        services.AddSingleton(provider);
        return services.BuildServiceProvider();
    }

    private sealed class CollectionClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Wikidata:Enabled"] = "true",
        ["Wikidata:Selections:0:BiographyId"] = "test",
        ["Wikidata:Selections:0:Qid"] = "Q123",
        ["Wikidata:Selections:0:BiographyUrl"] = NoticeUrl,
        ["Wikidata:Selections:1:BiographyId"] = "outside",
        ["Wikidata:Selections:1:Qid"] = "Q456",
        ["Wikidata:Selections:1:BiographyUrl"] = "https://example.test/outside"
    }).Build();

    private static ObservationSnapshot Notice(string source = "biographies", string personKey = "biographies:person:test")
    {
        ObservationEvidence Evidence(string key) => new(key, "page 1", "official_record", Observed, []);
        var document = new ObservationDocument("notice", "v1", "Administration de test", "Notice officielle",
            NoticeUrl, "Licence ouverte", DateTimeOffset.UtcNow, Observed, new string('a', 64));
        return new(source, document,
            [new PersonObservation(Evidence("person"), personKey, "Camille", "Exemple"),
            new OrganizationObservation(Evidence("office"), "office", "Service A", "administrative_service", "public", null, [], []),
            new PositionObservation(Evidence("role"), personKey, "office", "Direction", "administrative_assignment", "observed_current")],
            3, 0, new Dictionary<string, int>());
    }

    private static Task Project(IdentityProjection projection, string source, SnapshotResult result)
    {
        Assert.Equal("accepted", result.Outcome);
        return projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
    }

    private static Task<int> ReviewCount(NpgsqlConnection db, string source) => db.ExecuteScalarAsync<int>(
        "SELECT count(*) FROM ingestion.current_documentary_review WHERE source = @source", new { source });

    private static async Task AssertPrivate(NpgsqlConnection db, string source) => Assert.False(await db.QuerySingleAsync<bool>("""
        SELECT EXISTS (
            SELECT FROM ingestion.public_observation AS observation JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
            WHERE batch.source = @source
            UNION ALL SELECT FROM read_model.identity WHERE source = @source
            UNION ALL SELECT FROM read_model.graph_relation WHERE source = @source
        )
        """, new { source }));

    private static async Task AssertPrivateProof(NpgsqlDataSource dataSource, NpgsqlConnection db, string source)
    {
        var entry = await db.QueryFirstAsync<(long Revision, string Key)>("""
            SELECT revision, external_id FROM ingestion.current_documentary_review WHERE source = @source
            """, new { source });
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var forged = CanonicalReads.Reference("position", source, entry.Revision, entry.Key);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/sources/{forged}")).StatusCode);
    }

    private sealed class EntityProvider : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public long Revision { get; set; } = 10;
        public string Value { get; set; } = "Q42";
        public bool Missing { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Contains("ids=Q123&", request.RequestUri!.Query);
            Assert.DoesNotContain("Q456", request.RequestUri.Query);
            var entity = Missing ? """{"id":"Q123","missing":""}""" : $$$$$$"""
                {"id":"Q123","lastrevid":{{{{{{Revision}}}}}},"claims":{"P39":[
                  {"id":"{{{{{{ClaimA}}}}}}","rank":"normal","mainsnak":{"property":"P39","snaktype":"value","datavalue":{"value":{"id":"Q41"}}}},
                  {"id":"{{{{{{ClaimB}}}}}}","rank":"preferred","mainsnak":{"property":"P39","snaktype":"value","datavalue":{"value":{"id":"{{{{{{Value}}}}}}"}}},
                   "qualifiers":{"P580":[{"snaktype":"value","datavalue":{"value":{"time":"+2020-00-00T00:00:00Z","precision":9,"calendarmodel":"http://www.wikidata.org/entity/Q1985727"}}}]}}
                ]}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("{\"success\":1,\"entities\":{\"Q123\":" + entity + "}}", Encoding.UTF8, "application/json")
            });
        }
    }
}
