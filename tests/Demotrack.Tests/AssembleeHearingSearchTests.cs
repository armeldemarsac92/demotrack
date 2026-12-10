using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingSearchTests
{
    [Fact]
    public async Task SearchReturnsExactCatalogueNoticesPublishedAfterTheParisCutoff()
    {
        const string budget = "RAPPANR5L17B0468";
        const string information = "RINFANR5L17B0537";
        const string report = "RAPPANR5L17B0101";
        var archive = Archive(
            (budget, Notice(budget, null, Notice($"{budget}-tIII", null,
                Notice($"{budget}-tIII-a31", "2025-01-17T15:30:00+01:00", title: "Médias et livre")))),
            (information, Notice(information, "2025-01-16T23:45:00+00:00")),
            (report, Notice(report, "2025-01-16T22:45:00+00:00")));
        var handler = new SearchHandler(Page(3,
            Row("https://www.assemblee-nationale.fr/17/budget/plf2025/b0468-tIII-a31.asp"),
            Row("/17/rap-info/i0537.asp"),
            Row("/17/rapports/r0101.asp")), archive);
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var result = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", new DateOnly(2025, 1, 16), default);

        Assert.False(result.Incomplete);
        Assert.Collection(result.Reports,
            annex =>
            {
                Assert.Equal($"{budget}-tIII-a31", annex.Key);
                Assert.True(annex.UniqueAnnexOfTome);
                Assert.Equal("Médias et livre", annex.Title);
                Assert.Equal(new DateOnly(2024, 10, 19), annex.DepositDate);
                Assert.Equal("2025-01-17T15:30:00.0000000+01:00", annex.PublishedAt?.ToString("O"));
            },
            info =>
            {
                Assert.Equal(information, info.Key);
                Assert.Equal("2025-01-16T23:45:00.0000000+00:00", info.PublishedAt?.ToString("O"));
            });
        Assert.Equal("contenu=%22%C3%89lo%C3%AFse+d%E2%80%99Arcy%22", handler.SearchBody);
        Assert.Equal(1, handler.CatalogueRequests);

        var scheduled = await connector.ReadPublishedCatalogueAsync(new DateOnly(2025, 1, 17), new DateOnly(2025, 1, 17), default);
        Assert.Equal($"{budget}-tIII-a31", Assert.Single(scheduled.Reports).Key);
    }

    [Fact]
    public async Task SearchFindsTheSeventhResultWhenTheFirstSixWerePublishedAtTheCutoff()
    {
        var numbers = Enumerable.Range(101, 7).ToArray();
        var rows = numbers.Select(number => Row($"/17/rapports/r{number:0000}.asp")).ToArray();
        var archive = Archive(numbers.Select(number =>
        {
            var key = $"RAPPANR5L17B{number:0000}";
            var publishedAt = number == 107 ? "2025-01-17T15:30:00+01:00" : "2025-01-16T15:30:00+01:00";
            return (key, Notice(key, publishedAt));
        }).ToArray());
        var handler = new SearchHandler(Page(rows.Length, rows), archive);
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var result = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", new DateOnly(2025, 1, 16), default);

        Assert.False(result.Incomplete);
        Assert.Equal("RAPPANR5L17B0107", Assert.Single(result.Reports).Key);
        Assert.Equal(1, handler.CatalogueRequests);
    }

    [Fact]
    public async Task DepositDateAndExplicitCliKeySelectTheExactInformationReport()
    {
        const string key = "RINFANR5L17B0537";
        const string legacy = "RAPPANR5L17B0538";
        var day = new DateOnly(2024, 10, 19);
        var handler = new SearchHandler("", Archive(
            (key, Notice(key, "2025-01-17T15:30:00+01:00")),
            (legacy, Notice(legacy, "2025-01-17T14:00:00+01:00"))));
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        Assert.True(CanonicalImports.IsSupported(AssembleeHearingConnector.Source, $"{day:yyyy-MM-dd}/{key}"));
        var report = await connector.ReadDepositedReportAsync(day, key, default);
        Assert.Equal(key, report?.Key);
        Assert.Equal("2025-01-17T15:30:00.0000000+01:00", report?.PublishedAt?.ToString("O"));
        Assert.Null(await connector.ReadDepositedReportAsync(day.AddDays(1), key, default));
        Assert.Equal(legacy, Assert.Single(await connector.ReadCatalogueAsync(day, day, default)).Key);
    }

    [Fact]
    public async Task SearchDoesNotReadTheCatalogueForASupportedEmptyPageOrMinutes()
    {
        var pages = new[]
        {
            "<html><body><h1>Aucun résultat trouvé pour cette recherche</h1></body></html>",
            Page(1, Row("/17/cr-eco/24-25/c2425018.asp", "Date de réunion : 06/11/2024", "Compte rendu de réunion n° 18"))
        };
        foreach (var page in pages)
        {
            var handler = new SearchHandler(page);
            var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

            var result = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", new DateOnly(2024, 1, 1), default);

            Assert.Empty(result.Reports);
            Assert.False(result.Incomplete);
            Assert.Equal(0, handler.CatalogueRequests);
        }
    }

    [Fact]
    public async Task SearchMarksInvalidOrTruncatedResultsAndKeepsAllVerifiedReportsOnThePage()
    {
        var rows = new[]
        {
            Row("/17/rapports/r0100.asp"),
            Row("/17/rapports/r0100.asp", "Date de dépôt : 20/10/2024"),
            Row("/17/rapports/r0101.asp", "Date de dépôt : 20/10/2024"),
            Row("/17/rapports/r0102.asp"),
            Row("/17/rapports/r0103.asp"),
            Row("/17/rapports/r0104.asp"),
            Row("/17/rapports/r0105.asp"),
            Row("/17/rapports/r0106.asp"),
            Row("/17/rapports/r0107.asp"),
            Row("/17/rapports/r0108.asp")
        };
        var archive = Archive(Enumerable.Range(100, 9).Select(number =>
        {
            var key = $"RAPPANR5L17B{number:0000}";
            var publishedAt = number == 108 ? "2025-01-18T15:30:00+01:00" : "2025-01-17T15:30:00+01:00";
            return (key, Notice(key, publishedAt));
        }).ToArray());
        var paginated = Page(rows.Length + 1, rows).Replace("</dl>",
            """</dl><ul class="pagination-bootstrap"><li><a href="?offset=10">2</a></li></ul>""", StringComparison.Ordinal);
        var handler = new SearchHandler(paginated, archive);
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var result = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", new DateOnly(2025, 1, 16), default);

        Assert.True(result.Incomplete);
        Assert.Equal(["RAPPANR5L17B0108", .. Enumerable.Range(102, 6).Select(number => $"RAPPANR5L17B{number:0000}")],
            result.Reports.Select(report => report.Key));
        Assert.Equal(1, handler.CatalogueRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("term")]
    [InlineData("page")]
    [InlineData("previous link")]
    public async Task RejectsAReportPageThatConflictsWithTheSearch(string? mismatch)
    {
        const string address = "https://www2.assemblee-nationale.fr/recherche/resultats_recherche";
        const string contentQuery = """contenu:("" AND "Éloïse d’Arcy")""";
        var pageOne = new Uri($"{address}?legislature=17&tri=date&typeDoc=rapport&query={EncodedState(contentQuery, 0)}");
        var pageTwo = new Uri($"{pageOne.AbsoluteUri}&offset=10");
        var otherQuery = EncodedState("""contenu:("" AND "Autre recherche")""", 0);
        var previous = mismatch == "previous link"
            ? new Uri(pageOne.AbsoluteUri.Replace(EncodedState(contentQuery, 0), otherQuery, StringComparison.Ordinal))
            : pageOne;
        var numbers = Enumerable.Range(101, 11).ToArray();
        var archive = Archive(numbers.Select(number =>
        {
            var key = $"RAPPANR5L17B{number:0000}";
            return (key, Notice(key, "2025-01-17T15:30:00+01:00"));
        }).ToArray());
        var firstResults = Page(100, Row("/17/rapports/r0101.asp")).Replace("<dl class=\"results\">",
            $"""<dl class="results"><div class="alert-info"><a href="{WebUtility.HtmlEncode(pageOne.PathAndQuery)}">Rapports (11)</a></div>""",
            StringComparison.Ordinal);
        using var handler = new SearchHandler(firstResults, archive, new Dictionary<Uri, string>
        {
            [pageOne] = ReportPage(1, 1, pageTwo, changedTerm: false, numbers.Take(10).ToArray()),
            [pageTwo] = ReportPage(2, mismatch == "page" ? 1 : 2, previous, mismatch == "term", numbers.Skip(10).ToArray())
        });
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var cutoff = new DateOnly(2025, 1, 16);
        var through = new DateOnly(2025, 1, 18);
        var first = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", cutoff, through, null, default);
        Assert.Equal(pageOne, first.NextPage);
        Assert.Equal(11, first.Total);
        Assert.Empty(first.Reports);
        Assert.Equal(0, handler.CatalogueRequests);

        var reports = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", cutoff, through, first.NextPage, default);
        Assert.Equal(pageTwo, reports.NextPage);
        Assert.Equal(10, reports.Reports.Count);
        Assert.False(reports.Incomplete);

        var last = await connector.SearchPublishedReportsAsync("Éloïse", "d’Arcy", cutoff, through, reports.NextPage, default);
        Assert.Null(last.NextPage);
        var shouldReject = mismatch is not null;
        Assert.Equal(shouldReject, last.Incomplete);
        if (shouldReject)
        {
            Assert.Empty(last.Reports);
            Assert.Equal(1, handler.CatalogueRequests);
        }
        else
        {
            Assert.Equal("RAPPANR5L17B0111", Assert.Single(last.Reports).Key);
            Assert.Equal(2, handler.CatalogueRequests);
        }

        static string EncodedState(string q, int start)
        {
            object pageStart = start == 0 ? start : start.ToString(CultureInfo.InvariantCulture);
            var state = JsonSerializer.SerializeToUtf8Bytes(new { q, fq = "", rows = 10, start = pageStart });
            return Uri.EscapeDataString(Convert.ToBase64String(state));
        }

        static string ReportPage(int current, int active, Uri other, bool changedTerm, int[] numbers)
        {
            var query = changedTerm ? """contenu:("" AND "Autre recherche")""" : contentQuery;
            var state = EncodedState($"typeDocument:\"rapport\" AND {query}", (current - 1) * 10);
            var relevance = $"/recherche/resultats_recherche?legislature=17&tri=pertinence&query={state}";
            return $"""
            <html><body>
              <h1>Résultats de la recherche</h1>
              <div><p><strong>11</strong> résultats trouvés</p>
                <ul class="pagination-bootstrap">
                  <li class="active"><span class="current">{active}</span></li>
                  <li><a href="{WebUtility.HtmlEncode(other.PathAndQuery)}">{3 - current}</a></li>
                </ul>
                <dl class="results">
                  <div class="alert-info">
                    <a class="disabled">17e législature (X)</a>
                    <p class="disabled">Rapports (11)</p>
                    <a class="disabled">Trier par date (X)</a>
                    <a href="{WebUtility.HtmlEncode(relevance)}">Trier par pertinence</a>
                  </div>
                  {string.Concat(numbers.Select(number => Row($"/17/rapports/r{number:0000}.asp")))}
                </dl>
              </div>
            </body></html>
            """;
        }
    }

    [Theory]
    [InlineData("RAPPORT D’INFORMATION", true)]
    [InlineData("RAPPORT", false)]
    public async Task InformationReportRequiresItsExactCoverKind(string kind, bool matches)
    {
        const string key = "RINFANR5L17B0537";
        var report = new AssembleeHearingReport(key, "Rapport d’information fictif", new DateOnly(2024, 10, 19),
            new DateTimeOffset(2025, 1, 17, 15, 30, 0, TimeSpan.FromHours(1)));
        var html = $"""
            <html><body>
                <div class="assnatSection1">
                    <p>N° 537</p><p>ASSEMBLÉE NATIONALE</p>
                    <p>Enregistré à la Présidence de l’Assemblée nationale le 19 octobre 2024</p>
                    <p>{kind}</p>
                </div>
                <div class="assnatSection2"><p>Texte du rapport</p></div>
            </body></html>
            """;
        var connector = new AssembleeHearingConnector(new SearchHandler(html), TimeProvider.System);

        if (matches)
            Assert.Equal(report, (await connector.ReadReportAsync(key, report, default)).Report);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadReportAsync(key, report, default));
    }

    private static string Page(int count, params string[] rows) => $"""
        <html><body>
            <h1>Résultats de la recherche</h1>
            <div><p>Votre recherche porte sur : <i>&quot;Éloïse d’Arcy&quot;</i></p>
                <p><strong>{count}</strong> résultats trouvés</p><dl class="results">{string.Concat(rows)}</dl></div>
        </body></html>
        """;

    private static string Row(string link, string date = "Date de dépôt : 19/10/2024", string title = "Rapport fictif") => $"""
        <dt class="titre impair"><a title="Accédez au document" href="
            {link}
        ">{title}</a></dt>
        <dd class="date impair"><i class="fa fa-calendar"></i> {date}</dd>
        """;

    private static object Notice(string uid, string? publication, object? division = null, string? title = null) =>
        new
        {
            uid,
            classification = new { type = new { code = uid[..4] } },
            titres = new { titrePrincipal = title ?? uid },
            cycleDeVie = new { chrono = new { dateDepot = "2024-10-19", datePublicationWeb = publication } },
            divisions = new { division }
        };

    private static byte[] Archive(params (string Key, object Notice)[] notices)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (key, document) in notices)
            {
                using var entry = zip.CreateEntry($"json/document/{key}.json").Open();
                JsonSerializer.Serialize(entry, new { document });
            }
        }
        return buffer.ToArray();
    }

    private sealed class SearchHandler(string html, byte[]? archive = null, IReadOnlyDictionary<Uri, string>? pages = null) : HttpMessageHandler, IHttpClientFactory
    {
        public int CatalogueRequests { get; private set; }
        public string? SearchBody { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpContent content;
            if (request.RequestUri == AssembleeHearingConnector.CatalogueUrl)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                CatalogueRequests++;
                content = new ByteArrayContent(Assert.IsType<byte[]>(archive));
            }
            else if (request.Method == HttpMethod.Get && pages?.TryGetValue(request.RequestUri!, out var page) == true)
            {
                content = new StringContent(page, Encoding.UTF8, "text/html");
            }
            else
            {
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("https://www2.assemblee-nationale.fr/recherche/resultats_recherche", request.RequestUri?.AbsoluteUri);
                    Assert.Equal("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
                    SearchBody = await Assert.IsType<FormUrlEncodedContent>(request.Content).ReadAsStringAsync(token);
                }
                else
                {
                    Assert.Equal("https://www.assemblee-nationale.fr/dyn/opendata/RINFANR5L17B0537.html", request.RequestUri?.AbsoluteUri);
                }
                content = new StringContent(html, Encoding.UTF8, "text/html");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content };
        }
    }
}
