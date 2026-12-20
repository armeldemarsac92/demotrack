namespace Demotrack.Canonical.Ingestion;

internal sealed record ProfessionalPublisher(string Source, Action<IServiceCollection> Register,
    ProfessionalPublication.Attribution Attribution,
    Func<IServiceProvider, string?, CancellationToken, Task<SnapshotResult?>>? Import = null,
    Func<IServiceProvider, CancellationToken, Task<string>>? Search = null)
{
    internal static IReadOnlyList<ProfessionalPublisher> BuiltIn { get; } = Array.AsReadOnly<ProfessionalPublisher>(
    [
        new(EmployerAffiliationEnrichment.Source, EmployerAffiliationEnrichment.Register,
            ProfessionalPublication.Attribution.VerifiedPublisher, Search: EmployerAffiliationEnrichment.EnrichAsync),
        new(GroupeSosNewsPublication.Source, GroupeSosNewsPublication.Register,
            ProfessionalPublication.Attribution.Dated, GroupeSosNewsPublication.ImportAsync, GroupeSosAffiliationEnrichment.EnrichAsync),
        new(FranceInvestPublication.Source, FranceInvestPublication.Register,
            ProfessionalPublication.Attribution.Dated, FranceInvestPublication.ImportAsync)
    ]);
}
