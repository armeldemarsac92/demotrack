using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HearingConnectorProofTests
{
    private const string Date = "Mercredi 26 mars 2025";
    private const string First = "Mme Alix Personnefictive, directrice du Conseil fictif";
    private const string Last = "M. Émile Exemple, directeur de l’Organisme fictif";
    private const string CoverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
    private const string AppendixPath = "/rap/r24-999/r24-9991.html";
    private const string AppendixUrl = "https://www.senat.fr" + AppendixPath;
    private const string Heading = "LISTE DES PERSONNES ENTENDUES";

    [Fact]
    public async Task AssemblyReplaysTheExactEditionIncludingDateInterruptions()
    {
        const string key = "RINFANR5L17B0101";
        var depositedOn = new DateOnly(2025, 4, 5);
        var publishedAt = new DateTimeOffset(2025, 4, 7, 18, 30, 0, TimeSpan.FromHours(2));
        var bytes = Encoding.UTF8.GetBytes($"""
            <!doctype html><html><head><meta charset="utf-8"></head><body>
            <div class="assnatSection1"><p>N° 101</p><p>ASSEMBLÉE NATIONALE</p><p>RAPPORT D’INFORMATION</p>
                <p>Enregistré à la Présidence de l’Assemblée nationale le 5 avril 2025</p></div>
            <div class="assnatSection2"><h2 id="_Toc101">Liste des personnes entendues</h2>
                <p>{Date}</p><p>{First}</p><p></p><p>{Last}</p>
                <h2>Contributions écrites</h2><p>Texte hors audition.</p></div></body></html>
            """);
        using var factory = new Pages(request =>
        {
            Assert.Equal(AssembleeHearingConnector.OfficialReportUrl(key), request.RequestUri);
            return Content(bytes, "text/html");
        });
        var connector = new AssembleeHearingConnector(factory, TimeProvider.System);
        var asset = await connector.ReadAssetAsync(new(key, "Rapport fictif", depositedOn, publishedAt), default);

        Assert.Equal(publishedAt, asset.Document.ProviderUpdatedAt);
        Assert.Equal(new DateOnly(2025, 4, 7), asset.Document.PublishedOn);
        Assert.Equal(depositedOn, asset.DepositedOn);
        Assert.Equal([new("_Toc101@p1", Date), new("_Toc101@p2", First),
            new HearingPassage("_Toc101@p4", Last, DateContextInterrupted: true)], asset.Passages);
        AssertReplays(asset, AssembleeHearingReader.Definition.Proof, bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SenateHtmlReplaysTheExactEditionIncludingDateInterruptions(bool catalogue)
    {
        var cover = SenateReport($"<div id=\"toc\"><ul><li><a href=\"{AppendixPath}#toc1\">{Heading}</a></li></ul></div>");
        var appendix = SenateReport($"""
            <h2><a id="toc1"></a>{Heading}</h2><p>{Date}</p><p>{First}</p><p></p><p>{Last}</p>
            <h2>Contributions écrites</h2><p>Texte hors audition.</p>
            """);
        using var factory = new Pages(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.Contains(url, new[] { CoverUrl, AppendixUrl });
            return Content(url == CoverUrl ? cover : appendix, "text/html");
        });
        var connector = new SenatHearingObservations(factory, TimeProvider.System);
        var edition = catalogue
            ? await connector.ReadCatalogueReportAsync(new(new Uri(CoverUrl)), default)
            : await connector.ReadManualReportAsync(AppendixPath, default);
        var asset = Assert.IsType<HearingAsset>(edition.Asset);

        Assert.Null(asset.Document.PublishedOn);
        Assert.Equal(new DateOnly(2025, 4, 5), asset.DepositedOn);
        Assert.Equal([new("toc1@p1", Date), new("toc1@p2", First),
            new HearingPassage("toc1@p4", Last, DateContextInterrupted: true)], asset.Passages);
        AssertReplays(asset, SenateHearingReader.Definition.Proof, appendix);
    }

    [Fact]
    public async Task SenatePdfReplaysTheExactEdition()
    {
        const string pdfUrl = "https://www.senat.fr/rap/r24-999/r24-9991.pdf";
        var cover = SenateReport($"""
            <nav class="page-pagination"><div class="dropdown-menu">
                <a class="dropdown-item" href="{pdfUrl}">PDF</a></div></nav>
            """);
        var pdf = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audition-senat-fictive.pdf"));
        using var factory = new Pages(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.Contains(url, new[] { CoverUrl, pdfUrl });
            return url == CoverUrl ? Content(cover, "text/html") : Content(pdf, "application/pdf");
        });
        var connector = new SenatHearingObservations(factory, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await connector.ReadCatalogueReportAsync(new(new Uri(CoverUrl)), default)).Asset);

        Assert.Equal(new DateOnly(2025, 4, 5), asset.DepositedOn);
        var passage = Assert.Single(asset.Passages);
        Assert.Equal("page=4&line=3", passage.Locator);
        Assert.Equal(First, passage.Text);
        AssertReplays(asset, SenateHearingReader.Definition.Proof, pdf);
    }

    private static void AssertReplays(HearingAsset asset, HearingProofAdapter adapter, byte[] original)
    {
        Assert.Equal(original, asset.OriginalDocument);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), asset.Document.Sha256);
        // A grant can omit rows, while a replay must supply the entire edition for date checks.
        var selected = asset.Passages.Length > 1 ? new[] { asset.Passages[0], asset.Passages[^1] } : asset.Passages;
        var proof = new HearingAnnexProof(asset.Scope, asset.Document.Url, asset.Cover,
            selected.Select(p => p.Locator).ToArray(), asset.DepositedOn);
        Assert.True(proof.Matches(adapter, asset.Document.Url, asset.Document.Sha256, asset.OriginalDocument!,
            selected.Select(p => p.Text).ToArray(), out var edition));
        Assert.Equal(asset.Passages, edition);
    }

    private static byte[] SenateReport(string body) => Encoding.UTF8.GetBytes($"""
        <!doctype html><html><head><meta charset="utf-8"><link rel="canonical" href="{CoverUrl}"></head><body>
        <header><h1 class="page-title">Rapport fictif</h1>
            <p>Rapport n° 999 (2024-2025), déposé le <time date="2025-04-05">5 avril 2025</time></p></header>
        <div class="page-content"><section class="section">{body}</section></div></body></html>
        """);

    private static HttpContent Content(byte[] bytes, string mediaType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(mediaType);
        return content;
    }

    private sealed class Pages(Func<HttpRequestMessage, HttpContent> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = reply(request) });
    }
}
