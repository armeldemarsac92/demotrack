using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;

namespace Demotrack;

internal static class Telemetry
{
    public const string Name = "Demotrack";
    public static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly InstrumentAdvice<double> ProjectionLatencyBuckets = new()
    {
        HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120, 300, 900]
    };
    public static readonly Counter<long> Imports = Meter.CreateCounter<long>("demotrack.imports");
    public static readonly Histogram<double> ImportDuration = Meter.CreateHistogram<double>("demotrack.import.duration", "s");
    public static readonly Histogram<double> ProjectionDuration =
        Meter.CreateHistogram<double>("demotrack.projection.duration", "s", advice: ProjectionLatencyBuckets);
    public static readonly Histogram<double> ProjectionQueueDelay =
        Meter.CreateHistogram<double>("demotrack.projection.queue.delay", "s", advice: ProjectionLatencyBuckets);
    public static readonly Histogram<double> ResolutionDuration =
        Meter.CreateHistogram<double>("demotrack.resolution.duration", "s", advice: ProjectionLatencyBuckets);
    public static readonly Counter<long> ResolutionCandidates = Meter.CreateCounter<long>("demotrack.resolution.candidates.evaluated");
    public static readonly Counter<long> ResolutionDeferrals = Meter.CreateCounter<long>("demotrack.resolution.deferrals");
    public static readonly Counter<long> Records = Meter.CreateCounter<long>("demotrack.import.records");
    public static readonly Counter<long> DownloadBytes = Meter.CreateCounter<long>("demotrack.download.bytes", "By");
    public static readonly Counter<long> ProviderErrors = Meter.CreateCounter<long>("demotrack.provider.errors");
    public static readonly Histogram<double> GraphDuration = Meter.CreateHistogram<double>("demotrack.graph.duration", "ms");
    public static readonly Counter<long> GraphChanges = Meter.CreateCounter<long>("demotrack.graph.changes");
    public static readonly Counter<long> SourceChecks = Meter.CreateCounter<long>("demotrack.source.checks");
    public static readonly Histogram<double> SourceAge = Meter.CreateHistogram<double>("demotrack.source.age", "s");
    public static readonly Counter<long> IdentityReviews = Meter.CreateCounter<long>("demotrack.identity.reviews");
    public static readonly Gauge<long> EnrichmentBacklog = Meter.CreateGauge<long>("demotrack.enrichment.backlog");
    public static readonly Gauge<long> EnrichmentBacklogAge = Meter.CreateGauge<long>("demotrack.enrichment.backlog.age", "s");
    public static readonly Counter<long> EmployerSearches = Meter.CreateCounter<long>("demotrack.employer.searches");
    public static readonly Histogram<long> EmployerBacklog = Meter.CreateHistogram<long>("demotrack.employer.backlog");
    public static readonly Counter<long> EvidenceChecks = Meter.CreateCounter<long>("demotrack.enrichment.checks");
    public static readonly Histogram<double> EvidenceCheckDuration = Meter.CreateHistogram<double>("demotrack.enrichment.duration", "s");
}

internal sealed class HttpUrlRedaction : BaseProcessor<Activity>
{
    public override void OnEnd(Activity activity)
    {
        activity.SetTag("url.full", null);
        activity.SetTag("url.path", null);
        activity.SetTag("url.query", null);
        activity.SetTag("http.url", null);
        activity.SetTag("http.target", null);
    }
}
