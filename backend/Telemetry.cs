using System.Diagnostics;
using System.Diagnostics.Metrics;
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
    public static readonly Counter<long> Records = Meter.CreateCounter<long>("demotrack.import.records");
    public static readonly Counter<long> DownloadBytes = Meter.CreateCounter<long>("demotrack.download.bytes", "By");
    public static readonly Counter<long> ProviderErrors = Meter.CreateCounter<long>("demotrack.provider.errors");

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
                    .AddSource(Name, "Npgsql")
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
