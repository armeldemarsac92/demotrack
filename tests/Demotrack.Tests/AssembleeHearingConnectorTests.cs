using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingConnectorTests
{
    [Fact]
    public async Task Catalogue_UsesCivilDepositAndKeepsActualWebPublicationForEachDivision()
    {
        var archive = Archive(
            ("RAPPANR5L17B0102", Document("RAPPANR5L17B0102", "RAPP", "2024-10-17T00:00:00.000+02:00", null)),
            ("AVISANR5L17B0101", Document("AVISANR5L17B0101", "AVIS", "2024-10-16T00:00:00.000+02:00", null,
                Document("AVISANR5L17B0101-tI", "AVIS", "2024-10-16T00:00:00.000+02:00", "2024-11-04T21:20:00.000+01:00",
                    new[]
                    {
                        Document("AVISANR5L17B0101-tI-a7", null, "2024-10-16T00:00:00.000+02:00", null),
                        Document("AVISANR5L17B7777-tI", "AVIS", "2024-10-16T00:00:00.000+02:00", null)
                    }))),
            ("PIONANR5L17B0103", Document("PIONANR5L17B0103", "PION", "2024-10-16T00:00:00.000+02:00", null)),
            ("RAPPSNR5S000B0104", Document("RAPPSNR5S000B0104", "RAPP", "2024-10-16T00:00:00.000+02:00", null)));
        var handler = new FixtureHttpHandler(request =>
        {
            Assert.Equal(AssembleeHearingConnector.CatalogueUrl, request.RequestUri);
            return new ByteArrayContent(archive);
        });
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);
        var day = new DateOnly(2024, 10, 16);

        var reports = await connector.ReadCatalogueAsync(day, day, CancellationToken.None);

        Assert.Equal(["AVISANR5L17B0101", "AVISANR5L17B0101-tI", "AVISANR5L17B0101-tI-a7"],
            reports.Select(report => report.Key));
        Assert.All(reports, report => Assert.Equal(day, report.DepositDate));
        Assert.Null(reports[0].PublishedAt);
        Assert.Equal("2024-11-04T21:20:00.0000000+01:00", reports[1].PublishedAt?.ToString("O"));
        Assert.Equal("Rapport AVISANR5L17B0101-tI", reports[1].Title);
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0101-tI.html", reports[1].HtmlUrl.AbsoluteUri);
        Assert.Null(reports[2].PublishedAt);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => connector.ReadCatalogueAsync(day, day.AddDays(31), CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Report_ProvesOnlyNamedRolesInExplicitStandaloneHearingBlocks()
    {
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a href="#hearing">Liste des personnes auditionnées</a></p>
            <p><strong>Société Sommaire</strong></p><p>M. Adam Martin, directeur</p>
            <p class="assnatAN1PARTIE"><a id="ignored"></a><a id="hearing">LISTE DES PERSONNES AUDITIONNÉES</a></p>
            <p>M. Ernest Manuel, directeur</p>
            <p style="margin-top:18pt"><span style="font-weight:bold">Atelier fictif</span><strong>&nbsp;*</strong></p>
            <p><span>M.</span><span>&nbsp;</span><span>Gaël d’Arcy, responsable des affaires publiques France et Europe</span></p>
            <p>Mme Sarah d’Aubrac, directrice juridique, chargée des contrats</p>
            <p>Un paragraphe interrompt le bloc</p>
            <p>Mme Suzanne Guérin, directrice</p>
            <p><strong>Audition commune</strong></p>
            <p>Mme Agathe Morel, responsable juridique</p>
            <p><strong>Table-ronde de la filière fictive</strong></p>
            <p>M. Jacob Fabre, président</p>
            <p><strong>Entreprise Alpha et Entreprise Bêta</strong></p>
            <p>Mme Pauline Robert, cheffe de projet</p>
            <p><strong>Groupe fictif</strong></p>
            <p>M. Oscar Nicolas, directeur chez Société extérieure</p>
            <p>Mme Claudine Dupont, directrice exécutive de Société extérieure</p>
            <p>M. Louis Dupont, président de COSMO</p>
            <p>Mme Maëlle Mathieu, responsable du comité et directrice financière</p>
            <p>M. Nom, directeur des études</p>
            <p><strong>Contributions écrites</strong></p>
            <p><strong>Entreprise extérieure</strong></p>
            <p>Mme Elsa Denis, directrice de la communication</p>
            """, division: "<p>TOME I</p>");
        const string key = "AVISANR5L17B0101-tI";
        var observed = new AssembleeHearingReport(key, "Rapport fictif", new DateOnly(2024, 10, 16),
            new DateTimeOffset(2024, 11, 4, 21, 20, 0, TimeSpan.FromHours(1)));
        var bytes = Encoding.UTF8.GetBytes(html);
        var handler = new FixtureHttpHandler(request =>
        {
            Assert.Equal(observed.HtmlUrl, request.RequestUri);
            return HtmlContent(bytes);
        });
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Equal(observed, result.Report);
        Assert.Equal(observed.HtmlUrl.AbsoluteUri, result.Document.Url);
        Assert.Equal(observed.PublishedAt?.ToString("O"), result.Document.PublishedAt);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), result.Document.Sha256);
        Assert.Collection(result.Affiliations,
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Atelier fictif", "Gaël d’Arcy", "responsable des affaires publiques France et Europe",
                    $"{key}#hearing / annexe 1 / paragraphe 3",
                    "M. Gaël d’Arcy, responsable des affaires publiques France et Europe"), affiliation),
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Atelier fictif", "Sarah d’Aubrac", "directrice juridique, chargée des contrats",
                    $"{key}#hearing / annexe 1 / paragraphe 4", "Mme Sarah d’Aubrac, directrice juridique, chargée des contrats"), affiliation));
        await Assert.ThrowsAsync<ArgumentException>(
            () => connector.ReadReportAsync("AVISANR5L17B0101/../evil", observed, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => connector.ReadReportAsync("RAPPANR5L17B0102", observed, CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Report_AcceptsACompleteReportWithNoApplicableAppendix()
    {
        var html = ReportHtml("<p>La commission a examiné le projet de loi.</p>", kind: "RAPPORT", laterBody: true,
            division: "<p>TOME III</p><p>ANNEXE N° 7</p>");
        var handler = new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html)));
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);
        const string key = "RAPPANR5L17B0101-tIII-a7";
        var observed = new AssembleeHearingReport(key, "Rapport fictif", new DateOnly(2024, 10, 16), null);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Equal(observed, result.Report);
        Assert.Empty(result.Affiliations);
    }

    [Theory]
    [InlineData("html-fallback")]
    [InlineData("binary-pdf")]
    [InlineData("truncated")]
    [InlineData("wrong-report")]
    [InlineData("wrong-date")]
    [InlineData("sibling-tome")]
    [InlineData("sibling-annex")]
    public async Task Report_RejectsInvalidHttp200InsteadOfReturningAnEmptyReport(string failure)
    {
        var body = "<p>La commission a examiné le projet de loi.</p>";
        var content = failure switch
        {
            "html-fallback" => HtmlContent(Encoding.UTF8.GetBytes("""
                <!DOCTYPE html><html lang="fr-FR"><body>
                <h1>Assemblée nationale</h1><p>Le document N° 101 est momentanément indisponible.</p>
                </body></html>
                """)),
            "binary-pdf" => new ByteArrayContent("%PDF-1.6"u8.ToArray())
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") }
            },
            "truncated" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body)[..^14])),
            "wrong-date" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, date: "17 octobre 2024"))),
            "sibling-tome" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, division: "<p>TOME II</p>"))),
            "sibling-annex" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, division: "<p>TOME III</p><p>ANNEXE N° 8</p>"))),
            _ => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, number: 102)))
        };
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => content), TimeProvider.System);
        var key = failure switch
        {
            "sibling-tome" => "AVISANR5L17B0101-tI",
            "sibling-annex" => "AVISANR5L17B0101-tIII-a7",
            _ => "AVISANR5L17B0101"
        };
        var observed = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16), null);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => connector.ReadReportAsync(key, observed, CancellationToken.None));
    }

    private static string ReportHtml(string body, int number = 101, string kind = "AVIS",
        string date = "16 octobre 2024", string division = "", bool laterBody = false) => $"""
        <!DOCTYPE html><html lang="fr-FR"><head><meta charset="utf-8"></head><body>
        <div class="assnatSection1">
            <p>N°&nbsp;<span>{number}</span></p>
            <p>ASSEMBLÉE NATIONALE</p>
            <p>DIX-SEPTIÈME LÉGISLATURE</p>
            <p>Enregistré à la Présidence de l’Assemblée nationale<br>le {date}</p>
            <p>{kind}</p>
            {division}
        </div>
        {(laterBody ? "<div class=assnatSection2><p>&nbsp;</p></div>" : "")}
        <div class="assnatSection{(laterBody ? 3 : 2)}">{body}</div>
        </body></html>
        """;

    private static ByteArrayContent HtmlContent(byte[] bytes) => new(bytes)
    {
        Headers = { ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" } }
    };

    private static object Document(string uid, string? type, string deposit, string? publication, object? division = null) =>
        new
        {
            uid,
            classification = type is null ? null : new { type = new { code = type } },
            titres = new { titrePrincipal = $"Rapport {uid}" },
            cycleDeVie = new
            {
                chrono = new
                {
                    dateDepot = deposit,
                    datePublicationWeb = publication,
                    datePublication = "2024-11-12T00:00:00.000+01:00"
                }
            },
            divisions = new { division }
        };

    private static byte[] Archive(params (string Key, object Document)[] documents)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (key, document) in documents)
            {
                using var entry = zip.CreateEntry($"json/document/{key}.json").Open();
                JsonSerializer.Serialize(entry, new { document });
            }
        }

        return buffer.ToArray();
    }

    private sealed class FixtureHttpHandler(Func<HttpRequestMessage, HttpContent> reply)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = reply(request),
                RequestMessage = request
            });
        }
    }
}
