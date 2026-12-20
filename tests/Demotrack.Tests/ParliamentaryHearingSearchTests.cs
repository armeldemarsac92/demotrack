using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ParliamentaryHearingSearchTests
{
    private const string Name = "Alix Personnefictive";
    private const string Term = "\"" + Name + "\"";
    private const string AssemblyKind = ParliamentaryHearingImport.AssembleeSearch;
    private const string SenateKind = ParliamentaryHearingImport.SenateSearch;

    [Theory]
    [InlineData("Mme ALIX PERSONNEFICTIVE, rapporteure", true)]
    [InlineData("M. Alexis Personnefictive, rapporteur", false)]
    [InlineData("Mme Anne-Alix Personnefictive, rapporteure", false)]
    [InlineData("Mme Alix Personnefictive-Dupont, rapporteure", false)]
    public void DocumentaryLeadRequiresLiteralFullName(string text, bool expected)
    {
        var document = new ObservationDocument("fixture", "1", "fixture", "fixture", "https://example.test/fixture", "fixture",
            DateTimeOffset.UnixEpoch, null, "fixture");
        var asset = new HearingAsset(document, null, document.Url, [new("p1", text)]);
        Assert.Equal(expected, ParliamentaryHearingImport.MentionsApplicant(asset, "Alix", "Personnefictive"));
    }

    [PostgreSqlFact]
    public Task AssemblyResumesItsSavedPageAndPublicationPeriod() => WithDatabase(async (database, db) =>
    {
        await LeadAsync(db);
        var clock = new CollectionClock();
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var index = 0; index < 51; index++)
            {
                var key = ReportKey(index);
                using var entry = zip.CreateEntry($"json/document/{key}.json").Open();
                JsonSerializer.Serialize(entry, new
                {
                    document = new
                    {
                        uid = key,
                        classification = new { type = new { code = "RINF" } },
                        titres = new { titrePrincipal = "Rapport de qualification" },
                        cycleDeVie = new
                        {
                            chrono = new
                            {
                                dateDepot = "2024-10-16T00:00:00.000+02:00",
                                datePublicationWeb = index == 50 ? "2025-04-02T10:00:00.000+02:00" : "2024-11-04T10:00:00.000+01:00"
                            }
                        }
                    }
                });
            }
        }
        var offsets = new List<int>();
        var fail = false;
        using var pages = new OfficialPages(request =>
        {
            var url = request.RequestUri!;
            if (url == AssembleeHearingConnector.CatalogueUrl)
                return new ByteArrayContent(archive.ToArray());
            Assert.Equal("/recherche/resultats_recherche", url.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                offsets.Add(-1);
                return Html($"<h1>Résultats de la recherche</h1><div><p>Votre recherche porte sur : {Term}</p><p><strong>51</strong> résultats trouvés</p><dl class=\"results\"><div class=\"alert-info\"><a href=\"{AssemblyPage(0)}\">Rapports (51)</a></div></dl></div>");
            }
            var offset = int.Parse(QueryHelpers.ParseQuery(url.Query)["offset"].ToString());
            offsets.Add(offset);
            if (fail)
                throw new HttpRequestException("Page temporairement indisponible.");
            var rows = string.Concat(Enumerable.Range(offset, Math.Min(10, 51 - offset)).Select(index =>
                $"<dt class=\"titre\"><a title=\"Accédez au document\" href=\"{AssembleeHearingConnector.OfficialReportUrl(ReportKey(index))}\">Rapport</a></dt><dd class=\"date\">Date de dépôt : 16/10/2024</dd>"));
            var next = offset + 10 < 51 ? $"<li><a href=\"{AssemblyPage(offset + 10)}\">Suivant</a></li>" : "";
            return Html($"<h1>Résultats de la recherche</h1><div><p><strong>51</strong> résultats trouvés</p><dl class=\"results\"><div class=\"alert-info\"><span class=\"disabled\">17e législature (X)</span><span class=\"disabled\">Trier par date (X)</span><span class=\"disabled\">Rapports (51)</span><a href=\"{AssemblyPage(offset, relevance: true)}\">Trier par pertinence</a></div>{rows}</dl><ul class=\"pagination-bootstrap\"><li class=\"active\"><span class=\"current\">{offset / 10 + 1}</span></li>{next}</ul></div>");
        });
        using var ai = new HttpClient(new OfficialPages(_ => throw new InvalidOperationException("Aucune transmission autorisée.")));
        var service = Service(database, pages, ai, clock, AssemblyKind);

        Assert.Equal("incomplete-search", await service.EnrichAsync(AssemblyKind, default));
        Assert.Equal([-1, 0, 10, 20, 30], offsets);
        await DueAsync(db);
        clock.Now = clock.Now.AddDays(2);
        fail = true;
        Assert.Equal("incomplete-search", await service.EnrichAsync(AssemblyKind, default));
        Assert.Equal(40, offsets[^1]);
        fail = false;
        await DueAsync(db);
        Assert.Equal("no-documentary-claim", await service.EnrichAsync(AssemblyKind, default));
        Assert.Equal([-1, 0, 10, 20, 30, 40, 40, 50], offsets);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.parliamentary_hearing_search_progress"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.hearing_report_capture"));
    });

    [PostgreSqlFact]
    public Task SenateResumesAndCountsOnlyCurrentUnwithdrawnMentions() => WithDatabase(async (database, db) =>
    {
        await LeadAsync(db);
        var clock = new CollectionClock();
        const string withdrawn = "/compte-rendu-commissions/20250324/withdrawn.html";
        const string candidate = "/compte-rendu-commissions/20250324/candidate.html";
        var offsets = new List<int>();
        var periods = new List<string>();
        var exact = false;
        using var pages = new OfficialPages(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == withdrawn || url.AbsolutePath == candidate)
            {
                var label = url.AbsolutePath == withdrawn || exact ? Name : "Alexis Personnefictive";
                return Html($"""
                    <header><h1 class="page-title">COMPTES RENDUS DE LA COMMISSION</h1></header>
                    <div class="page-content"><div class="container">
                      <ul class="list-links"><li><a href="#toc1">Mercredi 26 mars 2025</a><ul>
                        <li><a href="#toc2">Audition commune</a></li></ul></li></ul>
                      <a name="toc1"></a><h2>Mercredi 26 mars 2025</h2><h3 id="toc2">Audition commune</h3>
                      <a name="par8"></a><p><strong>{label}, rapporteure</strong>. Intervention.</p>
                    </div></div>
                    """);
            }
            var query = QueryHelpers.ParseQuery(url.Query);
            string Value(string key) => query[key].ToString();
            var from = Value("de");
            var through = Value("au");
            periods.Add(through);
            var category = Value("rch");
            var offset = category == "gs" ? 0 : int.Parse(Value("off"));
            var form = $"""
                <form name="rechercheForm"><input name="rch" value="{category}"><input id="f_search_keyword" name="unk" value="{WebUtility.HtmlEncode(Term)}">
                <select name="dp"><option selected value="custom">Personnalisé</option></select>
                <input id="f_date_period_start" name="de" value="{from}"><input id="f_date_period_end" name="au" value="{through}">
                <input name="aff" value="ens"></form>
                """;
            string Row(string path) => $"<li><h3><a href=\"/basile/visio.do?id=c{path}\">Compte rendu</a></h3></li>";
            if (category == "gs")
                return Html($"<main>{form}<div id=\"resultatRecherche\"></div><div id=\"AutresCRCom\"><ol>{Row(withdrawn)}</ol><p><a href=\"/basile/rechercheAutresCRCom.do\">Tous les résultats</a></p></div></main>");
            var dates = $"du {from} au {through}";
            var echo = WebUtility.HtmlEncode($"/basile/abonnement/alerte/creation.do?rch={category}&_c={Uri.EscapeDataString(Term)}&dp=custom&aff=ens&de={CompactDate(from)}&au={CompactDate(through)}&off={offset}");
            var marker = $"<p><a href=\"{echo}\">Alerte</a></p>";
            if (category == "rs")
                return Html($"<main>{form}<div>{marker}<h3>Il n'y a aucun résultat pour cette recherche.</h3></div></main>");
            Assert.Equal("cs", category);
            offsets.Add(offset);
            var rows = string.Concat(Enumerable.Range(offset, Math.Min(10, 42 - offset)).Select(index => Row(index switch
            {
                40 => withdrawn,
                41 => candidate,
                _ => $"/compte-rendu-commissions/20240101/fixture{index}.html"
            })));
            return Html($"<main>{form}<div>{marker}<h2 id=\"resultatRecherche\">Résultats</h2><p><strong>42 comptes rendus des commissions</strong> <strong>{dates}</strong></p><section><h2>Comptes rendus des commissions</h2><p class=\"text-muted\">42 comptes rendus des commissions</p><ol>{rows}</ol><nav aria-label=\"Pagination\"><ul><li aria-current=\"page\">{offset / 10 + 1}</li></ul></nav></section></div></main>");
        });
        using var ai = new HttpClient(new OfficialPages(_ => throw new InvalidOperationException("Aucune transmission autorisée.")));
        var service = Service(database, pages, ai, clock, SenateKind);
        var senate = new SenatHearingObservations(pages, clock);
        var source = ParliamentaryHearingImport.SenateSource;
        Uri Official(string path) => new("https://www.senat.fr" + path);
        var asset = Assert.IsType<HearingAsset>((await senate.ReadCommissionMinutesAsync(Official(withdrawn), default)).Asset);
        Assert.True(await service.CaptureAsync(source, asset, "manual_import", default));
        await new SnapshotStore(database).WithdrawAsync(source, "document", asset.Document.Url, default);

        Assert.Equal("incomplete-search", await service.EnrichAsync(SenateKind, default));
        Assert.Equal([0, 10, 20, 30], offsets);
        await DueAsync(db);
        clock.Now = clock.Now.AddDays(2);
        Assert.Equal("no-documentary-claim", await service.EnrichAsync(SenateKind, default));
        Assert.Equal([0, 10, 20, 30, 40], offsets);
        Assert.All(periods, period => Assert.Equal("01/04/2025", period));

        exact = true;
        asset = Assert.IsType<HearingAsset>((await senate.ReadCommissionMinutesAsync(Official(candidate), default)).Asset);
        Assert.True(await service.CaptureAsync(source, asset, "manual_import", default));
        Assert.False(await service.CaptureAsync(source, asset, "manual_import", default));
        await DueAsync(db);
        Assert.Equal("incomplete-search", await service.EnrichAsync(SenateKind, default));
        await DueAsync(db);
        Assert.Equal("documentary-lead", await service.EnrichAsync(SenateKind, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.parliamentary_hearing_search_progress"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
    });

    private static Task LeadAsync(NpgsqlConnection db) => db.ExecuteAsync("""
        CREATE OR REPLACE VIEW knowledge.pending_parliamentary_affiliation AS
        SELECT 'fixture'::text AS request_key, 1::bigint AS revision, 'Alix'::text AS given_name,
            'Personnefictive'::text AS family_name, '2025-01-01'::date AS after_on;
        """);

    private static Task DueAsync(NpgsqlConnection db) => db.ExecuteAsync("""
        UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE lease_token IS NULL
        """);

    private static ParliamentaryHearingImport Service(NpgsqlDataSource database, IHttpClientFactory pages, HttpClient ai,
        TimeProvider clock, string kind)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ParliamentaryHearingImport.SearchEnabled(kind)] = "true"
        }).Build();
        return new(database, configuration, new AssembleeHearingConnector(pages, clock), new SenatHearingObservations(pages, clock),
            new DocumentExtraction(database, new LunaResponses(ai, "test", "qualification", false)), clock);
    }

    private static string ReportKey(int index) => $"RINFANR5L17B{index + 100:D4}";
    private static string CompactDate(string date) => string.Concat(date.Split('/').Reverse());

    private static string AssemblyPage(int offset, bool relevance = false)
    {
        var term = $"contenu:(\"\" AND {Term})";
        var state = Uri.EscapeDataString(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            q = relevance ? $"typeDocument:\"rapport\" AND {term}" : term,
            fq = "",
            rows = 10,
            start = relevance ? offset : 0
        })));
        var query = relevance ? $"legislature=17&tri=pertinence&query={state}" : $"legislature=17&tri=date&typeDoc=rapport&query={state}&offset={offset}";
        return WebUtility.HtmlEncode("/recherche/resultats_recherche?" + query);
    }

    private static HttpContent Html(string body) => new StringContent($"<!doctype html><html><head><meta charset=\"utf-8\"></head><body>{body}</body></html>", Encoding.UTF8, "text/html");

    private sealed class CollectionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2025, 4, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class OfficialPages(Func<HttpRequestMessage, HttpContent> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = reply(request) });
    }
}
