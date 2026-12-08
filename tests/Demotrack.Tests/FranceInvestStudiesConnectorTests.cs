using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Demotrack.Tests;

public sealed class FranceInvestStudiesConnectorTests
{
    private const string Catalogue = "/category/etudes/";
    private const string Pdf = "/wp-content/uploads/note.pdf";

    [Fact]
    public async Task ReadsDatedOfficialAttachmentsAndLocatedEditorialAttribution()
    {
        var pdf = BuildPdf();
        var site = new StudySite(new Dictionary<string, (byte[], string)>
        {
            [Catalogue] = Html(Page("", Catalogue + "page/2/")),
            [Catalogue + "page/2/"] = Html(Page("25 septembre 2025", Catalogue + "page/3/", "note")),
            [Catalogue + "page/3/"] = Html(Page("24 septembre 2025", Catalogue + "page/4/")),
            ["/previous/"] = Html("""
                <head><link rel="canonical" href="/previous/">
                <meta property="article:published_time" content="2025-09-26T14:30:00"></head>
                <body><main class="js-post" data-idpost="1"><h1 class="title">Étude de marché</h1></main></body>
                """),
            [Pdf] = (pdf, "application/pdf")
        });
        var connector = new FranceInvestStudiesConnector(site, TimeProvider.System);
        var publicationDate = new DateOnly(2025, 9, 25);

        var entry = Assert.Single(await connector.ReadCatalogueAsync(publicationDate, publicationDate, CancellationToken.None));
        Assert.Equal(publicationDate, entry.PublishedOn);
        Assert.Equal("Étude de marché", entry.Title);
        Assert.Equal(Catalogue + "page/2/", entry.CatalogueUrl.AbsolutePath);
        Assert.Equal("/note/", entry.ArticleUrl.AbsolutePath);
        var attachment = Assert.Single(entry.PdfUrls);
        Assert.Equal(Pdf, attachment.AbsolutePath);

        var study = await connector.ReadStudyAsync(entry, attachment, CancellationToken.None);
        Assert.Equal("2025-09-25", study.Document.PublishedAt);
        Assert.Equal(attachment.AbsoluteUri, study.Document.Url);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pdf)), study.Document.Sha256);
        Assert.Equal(new FranceInvestStudyRole("Alice", "Martin", "Directrice juridique", "Atelier Exemple",
            "Page PDF 1, bloc d’attribution 1"), Assert.Single(study.Roles));
        Assert.Equal([Catalogue, "/previous/", Catalogue + "page/2/", Catalogue + "page/3/", Pdf], site.Requests);
    }

    [Fact]
    public async Task KeepsAnArticleWithNoEligibleAttachments()
    {
        var site = new StudySite(new Dictionary<string, (byte[], string)>
        {
            [Catalogue] = Html(Page("25 septembre 2025", Catalogue + "page/2/", "note").Replace(Pdf, "/unavailable.pdf")),
            [Catalogue + "page/2/"] = Html(Page("24 septembre 2025", Catalogue + "page/3/"))
        });
        var connector = new FranceInvestStudiesConnector(site, TimeProvider.System);
        var date = new DateOnly(2025, 9, 25);

        var article = Assert.Single(await connector.ReadCatalogueAsync(date, date, CancellationToken.None));
        Assert.Empty(article.PdfUrls);
    }

    [Fact]
    public async Task RejectsPaginationThatLeavesTheOfficialCatalogue()
    {
        var site = new StudySite(new Dictionary<string, (byte[], string)>
        {
            [Catalogue] = Html(Page("25 septembre 2025", "https://example.test/category/etudes/page/2/"))
        });
        var connector = new FranceInvestStudiesConnector(site, TimeProvider.System);
        var date = new DateOnly(2025, 9, 25);

        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadCatalogueAsync(date, date, CancellationToken.None));
        Assert.Equal([Catalogue], site.Requests);
    }

    [Fact]
    public void TextlessPdfCannotConfirmTheAbsenceOfRoles()
    {
        var pdf = new PdfDocumentBuilder();
        pdf.AddPage(PageSize.A4);

        Assert.Throws<InvalidDataException>(() => FranceInvestStudyAttributions.Read(pdf.Build(), CancellationToken.None));
    }

    private static byte[] BuildPdf()
    {
        var builder = new PdfDocumentBuilder();
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        for (var number = 1; number <= 2; number++)
        {
            var page = builder.AddPage(PageSize.A4);
            page.AddText("Alice Martin", 11, new PdfPoint(40, 750), bold);
            page.AddText("Directrice juridique,", 10, new PdfPoint(40, 738), regular);
            page.AddText("Atelier Exemple", 10, new PdfPoint(40, 726), regular);
            page.AddText("alice@example.test", 8, new PdfPoint(40, 716), regular);
            page.AddText("La demande progresse au cours de ce dernier trimestre.", 10, new PdfPoint(168, 750), regular);
            page.AddText("Les volumes augmentent encore dans de nombreux domaines.", 10, new PdfPoint(168, 738), regular);
            page.AddText("Les acteurs de ce secteur abordent l'avenir avec confiance.", 10, new PdfPoint(168, 726), regular);

            if (number == 2)
            {
                page.AddText("Nina Roy", 11, new PdfPoint(480, 750), bold);
                page.AddText("Conseiller financier", 10, new PdfPoint(480, 738), regular);
                page.AddText("Autre Exemple", 10, new PdfPoint(480, 726), regular);
            }
        }
        return builder.Build();
    }

    private static string Page(string date, string next, string slug = "previous") => $$$"""
        <html><head><link rel="next" href="{{{next}}}">
        <script type="application/ld+json">{"@graph":[{"mainEntity":{"itemListElement":[{"position":"1","url":"/{{{slug}}}/"}]}}]}</script>
        </head><body><main class="js-post" data-idpost="1"><h1 class="title">Étude de marché</h1><p class="date">{{{date}}}</p></main>
        <div class="main-inner" data-post="1">
            <a class="wp-block-button__link" href="{{{Pdf}}}">Étude</a>
            <a class="wp-block-button__link" href="https://example.test/wp-content/uploads/copy.pdf">Copie</a>
            <a class="wp-block-button__link" href="/other.pdf">Autre lien</a>
            <a class="wp-block-button__link" href="/wp-content/uploads/2024/11/prior.pdf">Édition précédente</a>
            <ul><li><a href="/wp-content/uploads/old.pdf">Archive</a></li></ul>
        </div></body></html>
        """;

    private static (byte[], string) Html(string html) => (Encoding.UTF8.GetBytes(html), "text/html");

    private sealed class StudySite(IReadOnlyDictionary<string, (byte[] Body, string MediaType)> pages)
        : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Requests = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            var page = pages[path];
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(page.Body) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(page.MediaType);
            return Task.FromResult(response);
        }
    }
}
