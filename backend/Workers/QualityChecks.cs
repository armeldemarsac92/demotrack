using System.Diagnostics.Metrics;
using Demotrack.Graph;

namespace Demotrack.Workers;

internal sealed class QualityChecks(GraphStore graph, TimeProvider clock, ILogger<QualityChecks> logger)
{
    private static readonly Meter Meter = new(Telemetry.Name);
    private static readonly Gauge<long> Findings = Meter.CreateGauge<long>("demotrack.quality.findings");

    public async Task<Dictionary<string, object?>> RunAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("quality.graph.check");
        var now = clock.GetUtcNow().ToString("O");
        await graph.RecordIdentityCandidatesAsync(now, token);
        var result = await graph.RecordGraphQualityAsync(now, token);
        foreach (var (check, count) in result)
        {
            if (count is not long value) continue;
            Findings.Record(value, new KeyValuePair<string, object?>("check", check));
        }
        logger.LogInformation("Contrôle du graphe terminé le {CheckedAt}", result["checkedAt"]);
        return result;
    }
}
