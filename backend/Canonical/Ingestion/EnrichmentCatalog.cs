using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical.Ingestion;

internal sealed record EnrichmentJob(string Kind, string? Source, Func<IServiceProvider, CancellationToken, Task<string>> Run,
    Func<string, bool> Succeeded, Action<IServiceCollection>? Register = null, Func<IConfiguration, bool>? Scheduled = null,
    bool NamedCitations = false);

internal static class EnrichmentCatalog
{
    private static readonly EnrichmentJob[] Jobs =
    [
        new(HatvpConnector.Source, HatvpConnector.Source, HatvpDeclarationFields.EnrichAsync,
            outcome => outcome is "accepted" or "unchanged" or "read-only"),
        new(BodaccMandates.Source, BodaccMandates.Source,
            (services, token) => services.GetRequiredService<BodaccMandates>().RunAsync(1, token),
            outcome => outcome is not ("retry" or "rate-limited" or "history-incomplete" or "rejected" or "refused")),
        new(HatvpMobilityOpinionEnrichment.Kind, EthicsConnector.Source,
            (services, token) => services.GetRequiredService<MobilityOpinionReading>().RunAsync(token),
            outcome => outcome is "accepted" or "unchanged" or "read-only" or "idle" or "unverified",
            services => services.TryAddSingleton<MobilityOpinionReading>(),
            config => config.GetSection(MobilityOpinionReading.Readings).Exists(), NamedCitations: true)
    ];

    internal static EnrichmentJob? Find(string kind) => Jobs.SingleOrDefault(job => job.Kind == kind);

    internal static bool HasNamedCitations(string source) =>
        Jobs.Any(job => job.NamedCitations && (job.Kind == source || job.Source == source));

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
