using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal static class FranceInvestPublication
{
    internal const string Source = FranceInvestStudiesConnector.Source;
    internal const string MappingVersion = ProfessionalPublication.MappingVersion;
    internal static void Register(IServiceCollection services) => services.TryAddSingleton<FranceInvestStudiesConnector>();

    internal static Task<SnapshotResult?> ImportAsync(IServiceProvider services, string? selector, CancellationToken token) =>
        ProfessionalPublicationWindows.ImportAsync(services, Source, selector, async (from, through, cancellation) =>
        {
            var connector = services.GetRequiredService<FranceInvestStudiesConnector>();
            var articles = await connector.ReadCatalogueAsync(from, through, cancellation);
            var complete = true;
            foreach (var article in articles)
            {
                var articleId = "catalogue:" + DocumentExtraction.Digest(article.ArticleUrl.AbsoluteUri);
                var catalogueDigest = DocumentExtraction.Digest(JsonSerializer.Serialize(new
                {
                    article.Title,
                    article.PublishedOn,
                    article.ArticleUrl,
                    article.PdfUrls
                }));
                var metadata = new SourceDocument(articleId, FranceInvestStudiesConnector.Publisher, "Catalogue des études",
                    articleId, article.ArticleUrl.AbsoluteUri, article.Title, article.CapturedAt.ToString("O"),
                    article.PublishedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "catalogue", FranceInvestStudiesConnector.License, catalogueDigest);
                await ProfessionalPublication.CaptureAsync(services, Source, new(metadata, [], [], [article.ArticleUrl.AbsoluteUri]), cancellation);
                foreach (var pdf in article.PdfUrls)
                {
                    try
                    {
                        var study = await connector.ReadStudyAsync(article, pdf, cancellation);
                        var attachment = ProfessionalPublication.MappingVersion + ":" +
                            DocumentExtraction.Digest(article.ArticleUrl.AbsoluteUri + "\n" + pdf.AbsoluteUri);
                        foreach (var page in study.Pages)
                        {
                            var reference = pdf.AbsoluteUri + "#page=" + page.Number;
                            var document = study.Document with { ExternalId = attachment + ":page:" + page.Number, Url = reference };
                            await ProfessionalPublication.CaptureAsync(services, Source,
                                new(document, [page.Text], [$"Page PDF {page.Number}"],
                                    [articleId, catalogueDigest, article.ArticleUrl.AbsoluteUri, pdf.AbsoluteUri, study.Document.ExternalId, reference],
                                    PublicationKey: articleId), cancellation);
                        }
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.TooManyRequests } or InvalidDataException or
                        TimeoutException or UglyToad.PdfPig.Core.PdfDocumentFormatException or UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException)
                    {
                        complete = false;
                    }
                }
            }
            return complete;
        }, token);
}
