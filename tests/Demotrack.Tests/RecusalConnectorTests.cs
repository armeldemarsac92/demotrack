using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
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
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class RecusalConnectorTests
{
    private const string Archive = "Freemium_jorf_global_20261108-140000.tar.gz";
    private const string Export = "https://static.data.gouv.fr/resources/registre-de-prevention-des-conflits-d-interets/registre.xml";
    private const string Legifrance = "https://www.legifrance.gouv.fr";
    private const string ArticleId = "JORFARTI000000000001";
    private const string Excerpt = "La ministre ne connaît pas des décisions concernant cet organisme. Les attributions sont exercées par le Premier ministre.";

    [Fact]
    public void TheArchiveFollowsTheRegisterUnlessExplicitlyScheduled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Sync:Sources:recusals"] = "false";
        Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(config),
            schedule => schedule.Source is RecusalConnector.Source or RecusalArchiveObservations.Source);
        config["Sync:Sources:recusals-stock"] = "true";
        Assert.Contains(CanonicalWorker.EnabledSchedules(config), schedule => schedule.Source == RecusalArchiveObservations.Source);
    }

    [Fact]
    public async Task OriginalArticleMustConfirmTheRegisteredDecree()
    {
        using var provider = new Provider();
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var register = await connector.ReadAsync(default);
        var stock = await connector.ReadHistoricalAsync(default);
        Assert.Equal(2, register.Decrees.Length);
        Assert.Equal(1, register.Duplicates);
        var measure = Assert.Single(stock.Measures);
        Assert.Equal("2026-101", measure.ActNumber);
        Assert.Equal(Excerpt, measure.Passage);
        Assert.Equal("2026-04-04", measure.EffectiveAt);
        Assert.Equal(1, stock.Missing);
        Assert.Equal(0, stock.Ambiguous + stock.Unsupported);
    }

    [PostgreSqlFact]
    public Task OmissionKeepsTheOriginalRegisterAndAnExplicitWithdrawalHidesIt() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new Provider();
        var records = new RecusalObservations(new RecusalConnector(provider, TimeProvider.System), dataSource);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        async Task Publish()
        {
            var accepted = await store.AcceptAsync(await records.ReadAsync(default), default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, RecusalConnector.Source, accepted.Revision), default);
        }

        await Publish();
        var confirmation = await records.ReadAsync(default);
        var repeated = await store.AcceptAsync(confirmation, default);
        Assert.Equal("unchanged", repeated.Outcome);
        var confirmed = await db.QuerySingleAsync<DateTime>("SELECT last_confirmed_at FROM ingestion.batch WHERE id = @BatchId",
            new { repeated.BatchId });
        Assert.Equal(confirmation.Document.CollectedAt.UtcDateTime, confirmed, TimeSpan.FromMicroseconds(1));
        provider.NewRegister = true;
        await Publish();
        Assert.True(await projection.RebuildAsync(RecusalConnector.Source, default));
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var result = await http.GetFromJsonAsync<JsonElement>("/api/canonical/prevention");
        var items = result.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, items.Length);
        var old = items.Single(item => item.GetProperty("number").GetString() == "2026-102");
        var proof = Assert.Single(old.GetProperty("sources").EnumerateArray());
        Assert.Equal(1, proof.GetProperty("revision").GetInt64());
        var path = "/api/sources/" + proof.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(path)).StatusCode);
        await store.WithdrawAsync(RecusalConnector.Source, "observation", proof.GetProperty("observationKey").GetString()!, default);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);
        result = await http.GetFromJsonAsync<JsonElement>("/api/canonical/prevention");
        Assert.Equal(2, result.GetProperty("items").GetArrayLength());
    });

    [PostgreSqlFact]
    public Task MeasuresShowIndependentProofsAndWithdrawTheMatchingArticleOnly() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new Provider();
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var register = await new RecusalObservations(connector, dataSource).ReadAsync(default);
        var archiveSource = new RecusalArchiveObservations(connector, dataSource);
        var archive = await archiveSource.ReadAsync(default);
        // Previously admitted structured fields remain tied to the exact article bytes.
        archive = archive with
        {
            Observations = archive.Observations.Select(observation =>
            (Observation)(((RecusalObservation)observation) with
            {
                Scope = "La ministre ne connaît pas des décisions concernant cet organisme.",
                TransferTo = "le Premier ministre"
            })).ToArray()
        };
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        async Task Publish(ObservationSnapshot snapshot)
        {
            var accepted = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
        }
        await Publish(register);
        await Publish(archive);
        Assert.Equal("unchanged", (await store.AcceptAsync(archive, default)).Outcome);
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<JsonElement> Get(string path) => await http.GetFromJsonAsync<JsonElement>(path);
        var items = (await Get("/api/canonical/prevention")).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        var linked = items.Single(item => item.GetProperty("number").GetString() == "2026-101");
        Assert.Equal(Excerpt, linked.GetProperty("excerpt").GetString());
        Assert.Equal("le Premier ministre", linked.GetProperty("transferTo").GetString());
        Assert.Equal("2026-04-04", linked.GetProperty("effectiveAt").GetString());
        var sources = linked.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Equal(2, sources.Length);
        var archivedSource = sources.Single(source => source.GetProperty("source").GetString() == "recusals-stock");
        var documentKey = archivedSource.GetProperty("id").GetString();
        Assert.Equal($"{Legifrance}/jorf/article_jo/{ArticleId}", (await Get($"/api/sources/{documentKey}")).GetProperty("url").GetString());
        var first = await Get("/api/canonical/prevention?limit=1");
        var next = first.GetProperty("next").GetString();
        Assert.NotNull(next);
        Assert.Single((await Get($"/api/canonical/prevention?limit=1&after={next}")).GetProperty("items").EnumerateArray());
        Assert.Single((await Get("/api/prevention?type=deports&page=2&pageSize=1")).GetProperty("items").EnumerateArray());
        provider.ArchiveName = "Freemium_jorf_global_20261109-140000.tar.gz";
        await Publish(await archiveSource.ReadAsync(default));
        linked = (await Get("/api/canonical/prevention")).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("number").GetString() == "2026-101");
        Assert.Equal("le Premier ministre", linked.GetProperty("transferTo").GetString());
        provider.ArchiveName = "Freemium_jorf_global_20261110-140000.tar.gz";
        provider.ArticleExcerpt = "Le ministre ne traite pas les décisions concernant cet organisme.";
        await Publish(await archiveSource.ReadAsync(default));
        linked = (await Get("/api/canonical/prevention")).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("number").GetString() == "2026-101");
        Assert.Equal(provider.ArticleExcerpt, linked.GetProperty("excerpt").GetString());
        Assert.Equal(JsonValueKind.Null, linked.GetProperty("transferTo").ValueKind);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(archive, default));
        documentKey = linked.GetProperty("sources").EnumerateArray().Single(source =>
            source.GetProperty("source").GetString() == "recusals-stock").GetProperty("id").GetString();
        await store.WithdrawAsync("recusals-stock", "document", ArticleId, default);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/sources/{documentKey}")).StatusCode);
        linked = (await Get("/api/prevention")).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("number").GetString() == "2026-101");
        Assert.Equal(JsonValueKind.Null, linked.GetProperty("excerpt").ValueKind);
        Assert.Single(linked.GetProperty("sources").EnumerateArray());
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
    });

    [PostgreSqlFact]
    public Task WithdrawingACorrectionBeforeAdmissionHidesItsPredecessorAfterRebuild() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new Provider();
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var reader = new RecusalArchiveObservations(connector, dataSource);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        async Task Publish(ObservationSnapshot snapshot)
        {
            var accepted = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
        }
        var original = await reader.ReadAsync(default);
        await Publish(original);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
        var originalKey = Assert.Single(original.Observations).Evidence.DocumentAliases!.Single(alias => alias.StartsWith("recusals-stock:", StringComparison.Ordinal));
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/sources/" + originalKey)).StatusCode);

        provider.ArchiveName = "Freemium_jorf_global_20261109-140000.tar.gz";
        provider.ArticleExcerpt = "Nouvelle rédaction de l’article.";
        var correction = await reader.ReadAsync(default);
        var key = Assert.Single(correction.Observations).Evidence.DocumentAliases!.Single(alias => alias.StartsWith("recusals-stock:", StringComparison.Ordinal));
        await store.WithdrawAsync("recusals-stock", "document", key, default);
        await Publish(correction);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.recusal_observation"));
        Assert.True(await projection.RebuildAsync("recusals-stock", default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/sources/" + originalKey)).StatusCode);
    });

    [PostgreSqlFact]
    public Task CumulativeNoticesGuideStockAndVerifiedActIdentifiersReconcileWithoutConflicts() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new Provider();
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var registry = new RecusalObservations(connector, dataSource);
        var archive = new RecusalArchiveObservations(connector, dataSource);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        async Task Publish(ObservationSnapshot snapshot)
        {
            var accepted = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
        }
        await Publish(await registry.ReadAsync(default));
        provider.NewRegister = true;
        await Publish(await registry.ReadAsync(default));
        provider.ConfirmSecondNotice = true;
        await Publish(await archive.ReadAsync(default));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof WHERE source = 'recusals-stock'"));

        provider.FirstNoticeReference = Legifrance + "/jorf/id/JORFTEXT000000000001";
        provider.UpdatedAt = "2026-07-20T08:00:00Z";
        await Publish(await registry.ReadAsync(default));
        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<JsonElement[]> ReadMeasures() => (await http.GetFromJsonAsync<JsonElement>("/api/canonical/prevention"))
            .GetProperty("items").EnumerateArray().Where(item => item.GetProperty("number").GetString() == "2026-101").ToArray();
        Assert.Equal(2, Assert.Single(await ReadMeasures()).GetProperty("sources").GetArrayLength());

        provider.FirstNoticeReference = Legifrance + "/jorf/id/JORFTEXT000000000099";
        provider.UpdatedAt = "2026-08-20T08:00:00Z";
        await Publish(await registry.ReadAsync(default));
        Assert.Equal(2, (await ReadMeasures()).Length);

        provider.FirstNoticeReference = Legifrance + "/jorf/id/JORFTEXT000000000001";
        provider.UpdatedAt = "2026-09-20T08:00:00Z";
        await Publish(await registry.ReadAsync(default));
        await store.WithdrawAsync("recusals", "observation", "recusals:" + ArticleId, default);
        Assert.Equal("recusals-stock", Assert.Single(Assert.Single(await ReadMeasures()).GetProperty("sources").EnumerateArray()).GetProperty("source").GetString());
        await store.WithdrawAsync("recusals-stock", "document", "document:JORFTEXT000000000001", default);
        Assert.Empty(await ReadMeasures());
    });

    [PostgreSqlFact]
    public Task LegacyWithdrawalsCanResolveTheirOriginalIdentifiersWithoutStoringTheWithdrawnArticle() => WithDatabase(async (dataSource, db) =>
    {
        using var provider = new Provider { ConfirmSecondNotice = true };
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        foreach (var source in new[] { "recusals", "recusals-stock" })
        {
            await store.WithdrawAsync(source, "observation", "recusals:" + ArticleId, default);
            await store.WithdrawAsync(source, "document", "document:JORFTEXT000000000002", default);
        }
        foreach (var snapshot in new[] { await new RecusalObservations(connector, dataSource).ReadAsync(default),
                                        await new RecusalArchiveObservations(connector, dataSource).ReadAsync(default) })
        {
            var accepted = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
        }
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.recusal_observation WHERE article_id IS NOT NULL"));
    });

    private sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        public string ArchiveName { get; set; } = Archive;
        public bool NewRegister { get; set; }
        public bool ConfirmSecondNotice { get; set; }
        public string? FirstNoticeReference { get; set; }
        public string? UpdatedAt { get; set; }
        public string ArticleExcerpt { get; set; } = Excerpt;
        private static string Title(string number) => $"Décret n° {number} du 2 avril 2026 relatif aux attributions";
        private XElement RegisterRecord(string number, string nor) => new("Ministre",
            new XElement("Fonction", "Ministre chargée des fonctions de démonstration"),
            new XElement("Decret_conflit_2_1", new XElement("Titre_decret", Title(number)),
                new XElement("Url_decret", number == "2026-101" && FirstNoticeReference is { } reference
                    ? reference : $"{Legifrance}/eli/decret/2026/4/2/{nor}/jo/texte")));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.AbsoluteUri switch
            {
                "https://www.data.gouv.fr/api/1/datasets/5a3a630088ee38031ddf0a1e/" => new StringContent(JsonSerializer.Serialize(new
                {
                    resources = new[] { new { format = "xml", type = "main", url = Export, last_modified = UpdatedAt ?? (NewRegister ? "2026-06-20T08:00:00Z" : "2026-05-20T08:00:00Z") } }
                }), Encoding.UTF8, "application/json"),
                Export => new StringContent(new XElement("Gouvernements", new XElement("Gouvernement", new XElement("Ministere",
                    RegisterRecord("2026-101", "DEMO2600001D"), RegisterRecord("2026-101", "DEMO2600001D"),
                    NewRegister ? RegisterRecord("2026-103", "DEMO2600003D") : RegisterRecord("2026-102", "DEMO2600002D")))).ToString(), Encoding.UTF8, "application/xml"),
                JorfConnector.ExportBaseUrl => new StringContent($"<a href=\"{ArchiveName}\">Stock JORF</a>"),
                var archive when archive == JorfConnector.ExportBaseUrl + ArchiveName => new ByteArrayContent(Stock()),
                _ => throw new InvalidOperationException($"Appel inattendu à {request.RequestUri}.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }

        private byte[] Stock()
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            {
                Write("2026-101", "DEMO2600001D", ArticleId, "JORFTEXT000000000001");
                Write("2026-102", ConfirmSecondNotice ? "DEMO2600002D" : "DEMO2600003D", "JORFARTI000000000002", "JORFTEXT000000000002");
                void Write(string number, string nor, string article, string text)
                {
                    var path = $"article/JORF/ARTI/00/00/00/00/00/{article}.xml";
                    var xml = new XElement("ARTICLE",
                        new XElement("META", new XElement("META_COMMUN", new XElement("ID", article), new XElement("ORIGINE", "JORF"),
                            new XElement("URL", path)), new XElement("META_SPEC", new XElement("META_ARTICLE", new XElement("NUM", "1")))),
                        new XElement("CONTEXTE", new XElement("TEXTE", new XAttribute("cid", text), new XAttribute("nature", "DECRET"),
                            new XAttribute("num", number), new XAttribute("nor", nor), new XAttribute("date_publi", "2026-04-03"),
                            new XAttribute("date_signature", "2026-04-02"), new XElement("TITRE_TXT", new XAttribute("id_txt", text), Title(number)))),
                        new XElement("VERSIONS", new XElement("VERSION", new XElement("LIEN_ART", new XAttribute("origine", "LEGI"),
                            new XAttribute("num", "1"), new XAttribute("debut", "2026-04-04")))),
                        new XElement("BLOC_TEXTUEL", new XElement("CONTENU", new XElement("p", ArticleExcerpt))));
                    using var data = new MemoryStream(Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting)));
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "jorf/global/" + path) { DataStream = data });
                }
            }
            return output.ToArray();
        }
    }
}
