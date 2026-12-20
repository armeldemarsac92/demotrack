using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class GroupeSosAffiliationEnrichment
{
    internal static Task<string> EnrichAsync(IServiceProvider services, CancellationToken token) =>
        ProfessionalAffiliationSearch.RunCatalogueAsync(services, GroupeSosNewsConnector.Source, async (lead, cancellation) =>
        {
            var after = DateOnly.FromDateTime(lead.AfterOn);
            var today = DateOnly.FromDateTime(services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
            if (after >= today)
                return null;
            var connector = services.GetRequiredService<GroupeSosNewsConnector>();
            var catalogue = await connector.ReadAffiliationCatalogueAsync(after.AddDays(1), today, cancellation);
            return SelectCandidates(catalogue, lead.EmployerName, lead.UsageName, after)
                .Select(article => new ProfessionalAffiliationSearch.Candidate(article.ArticleUrl.AbsoluteUri,
                    DocumentExtraction.Digest(JsonSerializer.Serialize(new { article.PublishedOn, article.Title, article.Teaser })),
                    async token =>
                    {
                        var page = await connector.ReadArticleAsync(article, token);
                        return new(page.Document, page.Passages, page.Locators, [article.ArticleUrl.AbsoluteUri]);
                    })).ToArray();
        }, token);

    internal static GroupeSosCatalogueEntry[] SelectCandidates(IEnumerable<GroupeSosCatalogueEntry> catalogue,
        string employerName, string? usageName, DateOnly after)
    {
        var labels = new[] { employerName, usageName }.OfType<string>().Select(ObservationNames.Normalize)
            .Where(s => s.Length > 0).Distinct().Select(s => " " + s + " ").ToArray();
        return catalogue.Where(entry => entry.PublishedOn > after && labels.Any(label =>
                (" " + ObservationNames.Normalize(entry.Title) + " ").Contains(label, StringComparison.Ordinal) ||
                (" " + ObservationNames.Normalize(entry.Teaser) + " ").Contains(label, StringComparison.Ordinal)))
            .OrderByDescending(entry => entry.PublishedOn).ThenBy(entry => entry.ArticleUrl.AbsoluteUri, StringComparer.Ordinal)
            .ToArray();
    }
}
