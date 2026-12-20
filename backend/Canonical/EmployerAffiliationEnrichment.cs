using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal static class EmployerAffiliationEnrichment
{
    internal const string Source = EmployerAffiliationConnector.Source;
    internal static void Register(IServiceCollection services) => services.TryAddSingleton<EmployerAffiliationConnector>();

    internal static Task<string> EnrichAsync(IServiceProvider services, CancellationToken token) =>
        ProfessionalAffiliationSearch.RunAsync(services, Source, async (lead, stillEligible, cancellation) =>
        {
            if (!Uri.TryCreate(lead.WebsiteOrigin, UriKind.Absolute, out var website))
                return "publisher-unverified";
            var connector = services.GetRequiredService<EmployerAffiliationConnector>();
            var collected = await connector.ReadAsync(website, lead.Siren, lead.GivenName, lead.FamilyName, lead.EmployerName, cancellation);
            if (!await stillEligible(cancellation))
                return "lead-unavailable";
            if (collected.Publisher is not { } publisher)
                return collected.Outcome;
            var issuer = publisher.Document;
            await ProfessionalPublication.CaptureAsync(services, Source,
                new(issuer, publisher.Passages, publisher.Locators, [issuer.Url, lead.RequestKey], PublisherIdentity: true), cancellation);
            if (collected.Profile is not { } page)
                return collected.Outcome;
            if (!await stillEligible(cancellation))
                return "lead-unavailable";
            var outcome = await ProfessionalPublication.CaptureAsync(services, Source,
                new(page.Document, page.Passages, page.Locators, [page.Document.Url, lead.RequestKey, issuer.Url],
                    Publisher: new(issuer.ExternalId, issuer.Url, issuer.Sha256)), cancellation);
            return outcome == "captured" ? "publication-pending" : outcome;
        }, token, requiresWebsite: true);
}
