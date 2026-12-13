using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingPdfTests
{
    private const string CoverUrl = "https://www.senat.fr/rap/r25-631/r25-631.html";
    private const string PdfUrl = "https://www.senat.fr/rap/r25-631/r25-6311.pdf";
    private const string AnnexUrl = "https://www.senat.fr/rap/r25-631/r25-6314.html";
    private const string Heading = "LISTE DES PERSONNES ENTENDUES";
    private const string Employer = "Agence des conventions";
    private const string Position = "chargé des relations institutionnelles";
    private const string Witness = "Rémi VERT";
    private const string FormatLink = "<a class=\"dropdown-item\" href=\"r25-6311.pdf\">PDF</a>";
    private const string ContentsRoster = Heading + " ............................................................4";

    [Fact]
    public async Task MapsTheExplicitFinalWitnessWithPdfEvidenceAndTheNativeAffiliationKeys()
    {
        var pdf = ReadFixture();
        using var pdfSite = new ReportSite(pdf);
        using var htmlSite = new ReportSite(pdf, native: true);

        var snapshot = Assert.IsType<ObservationSnapshot>((await ReadReportAsync(pdfSite)).Snapshot);
        var html = await ReadReportAsync(htmlSite);
        var document = Assert.IsType<ObservationDocument>(html.AppendixDocument?.Document);
        var selection = new SenateHearingAnalysisSelection(document.Sha256, new HashSet<int> { 1, 2 });
        var approved = await ReadReportAsync(htmlSite, _ => selection);
        var input = Assert.IsType<SenateHearingAnalysisDocument>(approved.AnalysisInput);
        var native = SenatHearingObservations.BuildAnalysisSnapshot(input,
            [new(Witness, Employer, Position, null, null, 2, OrganizationParagraph: 1)], allowUndated: true);
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal(Witness, Assert.Single(snapshot.Observations.OfType<PersonObservation>()).FamilyName);
        Assert.Equal(Employer, Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).DisplayName);
        Assert.Equal(Position, position.Title);
        Assert.Equal("institutional_relations", position.PositionKind);
        Assert.Equal(new DateOnly(2026, 3, 5), position.Evidence.ObservedOn);
        Assert.Equal(new DateOnly(2026, 3, 4), position.AffiliationHearingOn);
        Assert.Equal(AffiliationIdentityRole.Mention, position.AffiliationIdentityRole);
        Assert.Equal("r25-631:hearings", snapshot.PublicationScope);
        Assert.Equal(native.Observations.Select(item => item.Evidence.ExternalId),
            snapshot.Observations.Select(item => item.Evidence.ExternalId));
        Assert.Equal(PdfUrl, snapshot.Document.Url);
        Assert.Equal("pdf-rules:1:2026-03-05", snapshot.Document.Version);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pdf)), snapshot.Document.Sha256);
        Assert.Equal($"{PdfUrl}#page=4 / dépôt du 2026-03-05 / ligne 4 / audition du 2026-03-04", position.Evidence.Locator);
        Assert.Equal([PdfUrl, CoverUrl], Assert.IsType<string[]>(snapshot.DocumentWithdrawalAliases));
        Assert.True(snapshot.TrackDocumentCorrections);
        Assert.All(snapshot.Observations, item => Assert.Equal(
            [new ObservationWithdrawalKey("document", PdfUrl), new("document", CoverUrl)],
            Assert.IsType<ObservationWithdrawalKey[]>(item.Evidence.WithdrawalKeys)));
    }

    [Theory]
    [InlineData("631", "632", "date de dépôt du PDF")]
    [InlineData("2025-2026", "2024-2025", "date de dépôt du PDF")]
    [InlineData("le 5 mars 2026", "le 4 mars 2026", "date de dépôt du PDF")]
    [InlineData("- 4 -", "- 5 -", "Les pages de la liste")]
    [InlineData(Employer, "Paris", "Aucune affiliation")]
    [InlineData(" 285 635 Tm (Agence", " 420 635 Tm (Agence", "Aucune affiliation")]
    [InlineData("AVANT-PROPOS ..................................3", "AVANT-PROPOS ..................................9", "fin du sommaire")]
    [InlineData(ContentsRoster, Heading + " ET DES CONTRIBUTIONS \\311CRITES .......................4", "mêle auditions et contributions")]
    public async Task RejectsMismatchedOrUnprovedPdfEvidence(string original, string replacement, string reason)
    {
        var pdf = ReadFixture();
        // The synthetic fixture uses uncompressed text streams. Preserve the PDF object offsets.
        var offset = pdf.AsSpan().IndexOf(Encoding.ASCII.GetBytes(original));
        Assert.True(offset >= 0);
        Assert.True(replacement.Length <= original.Length);
        Encoding.ASCII.GetBytes(replacement.PadRight(original.Length)).CopyTo(pdf.AsSpan(offset));
        using var site = new ReportSite(pdf);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadReportAsync(site));
        Assert.Contains(reason, error.Message);
    }

    [Theory]
    [InlineData("<a class=\"dropdown-item\" href=\"r25-631-syn.pdf\">PDF</a>", "application/pdf", 0)]
    [InlineData(FormatLink + FormatLink, "application/pdf", 0)]
    [InlineData(FormatLink, "text/html", 1)]
    public async Task RequiresOneDirectIntegralPdfFromTheOfficialFormatMenu(string links, string type, int requests)
    {
        using var site = new ReportSite(ReadFixture(), links, type);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadReportAsync(site));
        Assert.Equal(requests, site.PdfRequests);
    }

    private static Task<SenateHearingEdition> ReadReportAsync(ReportSite site,
        Func<string, SenateHearingAnalysisSelection?>? selectAnalysis = null) =>
        new SenatHearingObservations(site, TimeProvider.System)
            .ReadCatalogueReportAsync(new SenateHearingReport(new Uri(CoverUrl)), CancellationToken.None, selectAnalysis);

    private static byte[] ReadFixture()
    {
        using var fixture = typeof(SenatHearingPdfTests).Assembly
            .GetManifestResourceStream("Demotrack.Tests.Fixtures.SenatHearings.report.pdf")!;
        using var bytes = new MemoryStream();
        fixture.CopyTo(bytes);
        return bytes.ToArray();
    }

    private sealed class ReportSite(byte[] pdf, string formats = FormatLink, string type = "application/pdf", bool native = false)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int PdfRequests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri;
            HttpContent content;
            if (url == PdfUrl)
            {
                PdfRequests++;
                content = new ByteArrayContent(pdf);
                content.Headers.ContentType = new MediaTypeHeaderValue(type);
            }
            else
            {
                var body = url switch
                {
                    CoverUrl when native => $"""<div id="toc"><ul><li><a href="r25-6314.html#toc8">{Heading}</a></li></ul></div>""",
                    CoverUrl => $"""
                        <nav class="page-pagination"><div class="dropdown-menu">{formats}</div></nav>
                        <nav class="page-pagination"></nav>
                        """,
                    AnnexUrl => $"""<h2><span id="toc8"></span>{Heading}</h2><p><strong>{Employer}</strong></p><p>- M. {Witness}, {Position}.</p>""",
                    _ => throw new InvalidOperationException("Unexpected request for a Senate hearing fixture.")
                };
                content = new StringContent($"""
                    <html><head><link rel="canonical" href="{CoverUrl}"></head><body>
                    <header><div><h1 class="page-title">Les conventions</h1>
                    <p>Rapport d'information n° 631 (2025-2026), déposé le <time date="2026-03-05">5 mars 2026</time></p>
                    </div></header><div class="page-content"><section class="section">{body}</section></div></body></html>
                    """, Encoding.UTF8, "text/html");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }
}
