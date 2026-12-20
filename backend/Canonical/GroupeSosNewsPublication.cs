using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal static class GroupeSosNewsPublication
{
    internal const string Source = GroupeSosNewsConnector.Source;
    internal const string MappingVersion = ProfessionalPublication.MappingVersion;
    internal static void Register(IServiceCollection services) => services.TryAddSingleton<GroupeSosNewsConnector>();

    internal static Task<SnapshotResult?> ImportAsync(IServiceProvider services, string? selector, CancellationToken token) =>
        ProfessionalPublicationWindows.ImportAsync(services, Source, selector, async (from, through, cancellation) =>
        {
            var connector = services.GetRequiredService<GroupeSosNewsConnector>();
            var articles = await connector.ReadCatalogueAsync(from, through, cancellation);
            var complete = true;
            foreach (var article in articles)
            {
                try
                {
                    await CaptureAsync(services, connector, article, cancellation);
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.TooManyRequests } or InvalidDataException or TimeoutException)
                {
                    complete = false;
                }
            }
            return complete;
        }, token);

    internal static async Task<string> CaptureAsync(IServiceProvider services, GroupeSosNewsConnector connector,
        GroupeSosCatalogueEntry entry, CancellationToken token)
    {
        var article = await connector.ReadArticleAsync(entry, token);
        return await ProfessionalPublication.CaptureAsync(services, Source,
            new(article.Document, article.Passages, article.Locators, [entry.ArticleUrl.AbsoluteUri]), token);
    }
}
