using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record EnrichmentJob(string Kind, string? Source, Func<IServiceProvider, CancellationToken, Task<string>> Run,
    Func<string, bool> Succeeded, Action<IServiceCollection>? Register = null, Func<IConfiguration, bool>? Scheduled = null);

internal static class EnrichmentCatalog
{
    private static readonly EnrichmentJob[] Jobs =
    [
        new(HatvpConnector.Source, HatvpConnector.Source, HatvpDeclarationFields.EnrichAsync,
            outcome => outcome is "accepted" or "unchanged" or "read-only"),
        new(BodaccMandates.Source, BodaccMandates.Source,
            (services, token) => services.GetRequiredService<BodaccMandates>().RunAsync(1, token),
            outcome => outcome is not ("retry" or "rate-limited" or "history-incomplete" or "rejected" or "refused")),

        Biography(BiographyNotices.Ecologie),
        Biography(BiographyNotices.Bercy),
        Hearing(ParliamentaryHearingImport.AssembleeSource),
        Hearing(ParliamentaryHearingImport.SenateSource),
        HearingSearch(ParliamentaryHearingImport.AssembleeSearch, ParliamentaryHearingImport.AssembleeSource),
        HearingSearch(ParliamentaryHearingImport.SenateSearch, ParliamentaryHearingImport.SenateSource),

        new(HatvpMobilityOpinionEnrichment.Kind, EthicsConnector.Source,
            (services, token) => services.GetRequiredService<MobilityOpinionReading>().RunAsync(token),
            outcome => outcome is "accepted" or "unchanged" or "read-only" or "idle" or "unverified",
            services => services.TryAddSingleton<MobilityOpinionReading>(),
            config => config.GetSection(MobilityOpinionReading.Readings).Exists())
    ];


    private static EnrichmentJob Biography(BiographyNotices.ReadingAdapter adapter) => new(adapter.Source, adapter.Source,
        async (services, token) => (await BiographyNotices.ResumeAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<IConfiguration>(), adapter, services.GetRequiredService<DocumentExtraction>(), token,
            services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<TimeProvider>()))?.Outcome ?? "waiting",
        outcome => outcome is "accepted" or "unchanged" or "waiting" or "superseded" or "transfer-pending");
    private static EnrichmentJob Hearing(string source) => new(source, source,
        (services, token) => services.GetRequiredService<ParliamentaryHearingImport>().EnrichAsync(source, token),
        outcome => outcome is "accepted" or "unchanged" or "review-pending" or "date-review-pending" or "superseded",
        Scheduled: config => config.GetSection(ParliamentaryHearingImport.Authorizations(source)).Exists() ||
            source == ParliamentaryHearingImport.SenateSource);

    private static EnrichmentJob HearingSearch(string kind, string source) => new(kind, source,
        (services, token) => services.GetRequiredService<ParliamentaryHearingImport>().EnrichAsync(kind, token),
        outcome => outcome is "unchanged" or "documentary-lead" or "no-documentary-claim" or "lead-unavailable" or "superseded",
        Scheduled: config => config.GetValue<bool>(ParliamentaryHearingImport.SearchEnabled(kind)));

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
