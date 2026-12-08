using System.Net;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingSearchTests
{
    private const string Results = "<span id=\"resultatRecherche\"></span>";
    private const string NoResults = "<h3><b>Il n'y a aucun résultat pour cette recherche.</b></h3>";

    [Fact]
    public async Task FindsThreeDistinctOfficialReportCoversInSearchOrder()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="RapportsInfo"><ol>
            <li><a href="/basile/visio.do?id=1">Détail</a><a href="/rap/r25-702/r25-7027.html#toc8">Rapport</a></li>
            <li><a href="/rap/r25-702/r25-702.html">Doublon</a></li>
            <li><a href="https://www.senat.fr.example.org/rap/r25-703/r25-703.html">Autre site</a></li>
            <li><a href="/rap/r25-703/r25-704.html">Autre rapport</a></li>
            <li><a href="/rap/r25-703/r25-703.html?ref=autre">Autre URL</a></li>
            <li><a href="/notice-rapport/2025/r25-701-notice.html">Notice</a></li>
            <li><a href="/rap/r25-704/r25-704.html">Couverture</a></li>
            <li><a href="/rap/r25-705/r25-705.html">Quatrième rapport</a></li>
            </ol></section>
            <section id="DosLeg"><ol><li><a href="/rap/r25-706/r25-706.html">Autre section</a></li></ol></section>
            """));

        var reports = await SearchAsync(provider);

        Assert.Equal(["https://www.senat.fr/rap/r25-702/r25-702.html", "https://www.senat.fr/rap/r25-701/r25-701.html",
            "https://www.senat.fr/rap/r25-704/r25-704.html"], reports.Select(report => report.Url.AbsoluteUri));
    }

    [Theory]
    [InlineData(NoResults)]
    [InlineData(Results + "<section id=\"DosLeg\"><a href=\"/rap/r25-701/r25-701.html\">Dossier</a></section>")]
    public async Task RecognizesAnOfficialSearchWithoutReportResults(string results)
    {
        using var provider = new SearchPage(Page(results));

        Assert.Empty(await SearchAsync(provider));
    }

    [Theory]
    [InlineData("<h1>Erreur</h1>")]
    [InlineData(Results + "<section id=\"RapportsInfo\"><p>Rapports</p></section>")]
    [InlineData(Results + "<section id=\"RapportsInfo\"><ol><li><a href=\"/basile/visio.do?id=1\">Rapport</a></li></ol></section>")]
    public async Task RejectsAnUnexpectedPageAsProviderDrift(string results)
    {
        using var provider = new SearchPage(Page(results));

        await Assert.ThrowsAsync<InvalidDataException>(() => SearchAsync(provider));
    }

    private static string Page(string results) => $"""
        <html><body><main>
        <form name="rechercheForm"><input id="f_search_keyword" name="unk" value="&quot;Zéphyron Nimbétoile&quot;"></form>
        {results}</main>
        </body></html>
        """;

    private static Task<IReadOnlyList<SenateHearingReport>> SearchAsync(SearchPage page) =>
        new SenatHearingObservations(page, TimeProvider.System).SearchReportsAsync(" Zéphyron ", "Nimbétoile", CancellationToken.None);

    private sealed class SearchPage(string html) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SenatHearingObservations.Source, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://www.senat.fr/basile/rechercheGlobale.do?rch=gs&radio=dp&dp=20%20ans&unk=%22Z%C3%A9phyron%20Nimb%C3%A9toile%22",
                request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }
}
