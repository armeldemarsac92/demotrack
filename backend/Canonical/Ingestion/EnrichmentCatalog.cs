using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record EnrichmentJob(string Kind, string? Source, Func<IServiceProvider, CancellationToken, Task<string>> Run,
    Func<string, bool> Succeeded, Action<IServiceCollection>? Register = null, Func<IConfiguration, bool>? Scheduled = null,
    TimeSpan? IdleInterval = null, TimeSpan? ContinuationInterval = null);

internal static class EnrichmentCatalog
{
    private static readonly EnrichmentJob[] Jobs =
    [
        new(HatvpConnector.Source, HatvpConnector.Source, HatvpDeclarationFields.EnrichAsync,
            outcome => outcome is "accepted" or "unchanged" or "read-only" || DocumentExtraction.AwaitingBatch(outcome)),
        new(BodaccMandates.Source, BodaccMandates.Source,
            (services, token) => services.GetRequiredService<BodaccMandates>().RunAsync(1, token),
            outcome => outcome is not ("retry" or "rate-limited" or "history-incomplete" or "rejected" or "refused")),
        // Resume only previously admitted manual selections. Enabling this
        // continuation does not opt the installation into a monthly collection.
        new("biography-manifest", null, async (services, token) =>
            (await BiographyNotices.ResumeManifestAsync(services, token))?.Outcome ?? "idle",
            outcome => outcome is "idle" or "unchanged" or "accepted" or "analysis-queued" or "superseded",
            services => CanonicalHost.RegisterImports(services, [BiographyConnector.Source]),
            config => config[$"Sync:Sources:{BiographyConnector.Source}"] is null &&
                SourceCatalog.Get(BodaccMandates.Source).IsEnabled(config) &&
                config.GetSection(BodaccAdministration.Authorizations).Exists()),
        Biography(BiographyNotices.Ecologie),
        Biography(BiographyNotices.Bercy),
        .. HearingSource.BuiltIn.Select(Hearing),
        .. HearingSource.BuiltIn.Select(HearingSearch),
        .. ProfessionalPublisher.BuiltIn.Select(Publication),
        new(HatvpMobilityOpinionEnrichment.Kind, EthicsConnector.Source,
            (services, token) => services.GetRequiredService<MobilityOpinionReading>().RunAsync(token),
            outcome => outcome is "accepted" or "unchanged" or "read-only" or "idle" or "unverified" or "openai-batch",
            services => services.TryAddSingleton<MobilityOpinionReading>(),
            config => config.GetSection(MobilityOpinionReading.Readings).Exists()),
        new("identity-candidates", null, IdentityJobs.AuditAsync, outcome => outcome is "idle" or "more",
            Scheduled: _ => true, IdleInterval: TimeSpan.FromMinutes(1)),
        new("identity", null, IdentityJobs.ReconcileAsync, outcome => outcome is "idle" or "more",
            Scheduled: _ => true, IdleInterval: TimeSpan.FromMinutes(1)),
        new(ConceptDecisionStore.Kind, null,
            (services, token) => services.GetRequiredService<ConceptDecisionEnrichment>().RunAsync(token),
            outcome => outcome is "concept-judgment-recorded" or "concept-equivalent" or "concept-different" or "concept-indeterminate" or "concept-refused" or "openai-batch" or "idle",
            ConceptDecisionEnrichment.Register,
            config => config.GetValue("Canonical:ConceptDecisions:Enabled", false))
    ];

    internal static EnrichmentJob Publication(ProfessionalPublisher publisher) => new(publisher.Source, publisher.Source,
        publisher.Search ?? (async (services, token) =>
            (await ProfessionalPublication.ResumeAsync(services, publisher.Source, token))?.Outcome ?? "waiting"),
        PublicationSearchSucceeded, Scheduled: config => publisher.Search is not null ||
            config.GetSection(ProfessionalPublication.Authorizations).Exists());

    private static bool PublicationSearchSucceeded(string outcome) => outcome is "accepted" or "unchanged" or "waiting" or
        "documented" or "publication-pending" or "evidence-pending" or "lead-unavailable" or "publisher-unverified" or "search-partial" or
        "no-documentary-claim" or "search-window-pending" or "transfer-pending" or "superseded" or "unverified" or "lead-ambiguous" or "no-anchored-fact" ||
        DocumentExtraction.AwaitingBatch(outcome);

    private static EnrichmentJob Biography(BiographyNotices.ReadingAdapter adapter) => new(adapter.Source, adapter.Source,
        async (services, token) => (await BiographyNotices.ResumeAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<IConfiguration>(), adapter, services.GetRequiredService<DocumentExtraction>(), token,
            services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<TimeProvider>()))?.Outcome ?? "waiting",
        outcome => outcome is "accepted" or "unchanged" or "waiting" or "superseded" or "transfer-pending");
    internal static EnrichmentJob Hearing(HearingSource reader) => new(reader.Source, reader.Source,
        (services, token) => services.GetRequiredService<ParliamentaryHearingImport>().EnrichAsync(reader.Source, token),
        outcome => outcome is "accepted" or "unchanged" or "review-pending" or "date-review-pending" or "superseded",
        Scheduled: config => config.GetSection(reader.Authorizations).Exists() || reader.HasArchivedReadings);

    internal static EnrichmentJob HearingSearch(HearingSource reader) => new(reader.SearchKind, reader.Source,
        (services, token) => services.GetRequiredService<ParliamentaryHearingImport>().EnrichAsync(reader.SearchKind, token),
        outcome => outcome is "unchanged" or "documentary-lead" or "no-documentary-claim" or "lead-unavailable" or "superseded",
        Scheduled: config => config.GetValue<bool>(ParliamentaryHearingImport.SearchEnabled(reader.SearchKind)));

    internal static EnrichmentJob? Find(string kind) => Jobs.SingleOrDefault(job => job.Kind == kind);

    // Some jobs follow a source's own polling cycle. Only independent work is scheduled here.
    internal static EnrichmentJob[] Scheduled(IConfiguration config) =>
        config.GetValue("Sync:Enabled", true) && config.GetValue("Canonical:Enrichment:Enabled", true)
            ? Jobs.Where(job => job.Scheduled?.Invoke(config) == true &&
                config.GetValue($"Sync:Sources:{job.Kind}", true) &&
                (job.Source is null || SourceCatalog.Find(job.Source)?.IsEnabled(config) != false)).ToArray()
            : [];

    internal static async Task<int> ExecuteAsync(EnrichmentJob job, IServiceProvider services, CancellationToken token)
    {
        try
        {
            var outcome = await job.Run(services, token);
            Console.WriteLine($"Demotrack canonical {job.Kind} {outcome}");
            return job.Succeeded(outcome) ? 0 : 1;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Enrichissement {job.Kind} interrompu ({error.GetType().Name}).");
            return 1;
        }
    }
}
