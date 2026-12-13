using System.Diagnostics;
using System.Diagnostics.Metrics;
using MassTransit.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Demotrack;

internal static class Telemetry
{
    public const string Name = "Demotrack";
    public static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);
    public static readonly Counter<long> Imports = Meter.CreateCounter<long>("demotrack.imports");
    public static readonly Histogram<double> ImportDuration = Meter.CreateHistogram<double>("demotrack.import.duration", "s");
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

    public static void Configure(IHostApplicationBuilder builder, string service)
    {
        var consoleTelemetry = builder.Configuration.GetValue<bool>("Telemetry:Console");
        var otlpTelemetry = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService(service))
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation()
                    .AddSource(Name, DiagnosticHeaders.DefaultListenerName, "Npgsql")
                    .AddProcessor(new HttpUrlRedaction());
                if (consoleTelemetry) tracing.AddConsoleExporter();
                if (otlpTelemetry) tracing.AddOtlpExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddMeter(Name, "Npgsql");
                if (consoleTelemetry) metrics.AddConsoleExporter();
                if (otlpTelemetry) metrics.AddOtlpExporter();
            });
        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeScopes = true;
            if (consoleTelemetry) options.AddConsoleExporter();
            if (otlpTelemetry) options.AddOtlpExporter();
        });
    }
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
