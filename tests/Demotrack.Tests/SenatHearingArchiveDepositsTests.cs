using System.Net;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingArchiveDepositsTests
{
    private static readonly DateOnly DepositDate = new(2025, 3, 5);
    private const string InformationPath = "/rapports/rapports-information-2024-2025.html";
    private const string DepositsPath = "/dossiers-legislatifs/depots/depots-2024.html";
    private const string InformationNotice = "/notice-rapport/2024/r24-400-notice.html";
    private const string InformationCover = "/rap/r24-400/r24-400.html";
    private const string LegislativeCover = "/rap/l24-407/l24-407.html";

    [Fact]
    public async Task DiscoversOnlyPrimaryReportsDepositedInTheWindowAndMergesValidatedReferences()
    {
        using var pages = new Pages(Deposits(
            DepositRow(LegislativeCover, 407, "5 mars 2025"),
            DepositRow(InformationCover, 400, "5 mars 2025"),
            DepositRow("/rap/l24-408/l24-408.html", 408, "6 mars 2025"),
            DepositRow("https://example.test/rap/l24-409/l24-409.html", 409, "5 mars 2025"),
            DepositRow("/dossierleg/pjl24-104.html", 410, "5 mars 2025"),
            DepositRow("/notice-rapport/2024/r24-411-notice.html", 411, "5 mars 2025",
                "Note scientifique de l'Office faite par Mme")));
        var source = new SenatHearingObservations(pages, TimeProvider.System);

        var catalogue = await source.ReadArchivedReportsAsync(DepositDate, DepositDate, CancellationToken.None);

        Assert.Equal([LegislativeCover, InformationCover], catalogue.Reports.Select(report => report.Url.AbsolutePath));
        Assert.All(catalogue.Reports, report => Assert.Equal(("2024-2025", DepositDate), report.ArchivedDeposit));
        Assert.Equal("dépôts/2024-2025/4", Assert.Single(catalogue.InvalidRows));
    }

    [Fact]
    public async Task RejectsTheCombinedCatalogueWhenItExceedsTheReportLimit()
    {
        using var pages = new Pages(Deposits(Enumerable.Range(1, 64)
            .Select(number => DepositRow($"/rap/l24-{number:000}/l24-{number:000}.html", number, "5 mars 2025")).ToArray()));
        var source = new SenatHearingObservations(pages, TimeProvider.System);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.ReadArchivedReportsAsync(DepositDate, DepositDate, CancellationToken.None));

        Assert.Contains("65 rapports", error.Message);
    }

    [Fact]
    public async Task PropagatesTemporaryFailureInsteadOfReturningOnlyInformationReports()
    {
        using var pages = new Pages("", HttpStatusCode.ServiceUnavailable);
        var source = new SenatHearingObservations(pages, TimeProvider.System);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            source.ReadArchivedReportsAsync(DepositDate, DepositDate, CancellationToken.None));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    private static string Deposits(params string[] rows) => $"""
        <html><body><article class="page">
        <header><h1 class="page-title">Documents déposés au Sénat - session 2024-2025</h1></header>
        <div class="page-content"><div class="container">{string.Join("", rows)}</div></div>
        </article></body></html>
        """;

    private static string DepositRow(string href, int number, string date, string description = "Au sujet du") => $"""
        <li class=flgris><span><a href="{href}">N°&nbsp;{number}</a>&nbsp;: Une convention</span> (dépôt le {date})<br>
        {description} <a href="/rap/l24-300/l24-300.html">rapport antérieur</a>.</li>
        """;

    private sealed class Pages(string deposits, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (responseStatus, html) = request.RequestUri!.AbsolutePath switch
            {
                DepositsPath => (status, deposits),
                InformationPath => (HttpStatusCode.OK, $"""
                    <html><body><article class="page">
                    <h1 class="page-title">Liste des rapports d'information de l'année parlementaire 2024-2025</h1>
                    <div class="col-md-8"><ul><li><ul class="list-links"><li>
                    <a href="{InformationNotice}">Rapport d'information n° 400 (2024-2025)</a> du 5 mars 2025
                    </li></ul></li></ul></div></article></body></html>
                    """),
                _ => throw new InvalidOperationException($"Unexpected request to {request.RequestUri}.")
            };
            return Task.FromResult(new HttpResponseMessage(responseStatus)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }
}
