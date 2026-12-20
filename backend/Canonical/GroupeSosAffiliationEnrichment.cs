using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class GroupeSosAffiliationEnrichment
{
    internal static Task<string> EnrichAsync(IServiceProvider services, CancellationToken token) =>
        ProfessionalAffiliationSearch.RunAsync(services, GroupeSosNewsConnector.Source, async (lead, stillEligible, cancellation) =>
        {
            var after = DateOnly.FromDateTime(lead.AfterOn);
            var today = DateOnly.FromDateTime(services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
            if (after >= today)
                return "search-window-pending";
            var connector = services.GetRequiredService<GroupeSosNewsConnector>();
            var catalogue = await connector.ReadAffiliationCatalogueAsync(after.AddDays(1), today, cancellation);
            if (!await stillEligible(cancellation))
                return "lead-unavailable";
            var candidates = SelectCandidates(catalogue, lead.EmployerName, lead.UsageName, after);
            if (candidates.Length == 0)
                return "no-documentary-claim";
            var captured = false;
            foreach (var article in candidates.Take(3))
            {
                if (!await stillEligible(cancellation))
                    return "lead-unavailable";
                var page = await connector.ReadArticleAsync(article, cancellation);
                if (!await stillEligible(cancellation))
                    return "lead-unavailable";
                captured |= await ProfessionalPublication.CaptureAsync(services, GroupeSosNewsConnector.Source,
                    new(page.Document, page.Passages, page.Locators, [article.ArticleUrl.AbsoluteUri]), cancellation) == "captured";
            }
            return candidates.Length > 3 ? "search-capacity" : captured ? "publication-pending" : "transfer-pending";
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
            .Take(4).ToArray();
    }
}
