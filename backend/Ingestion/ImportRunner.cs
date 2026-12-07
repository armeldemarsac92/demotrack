using System.Diagnostics;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class ImportRunner(GraphStore graph, TimeProvider clock, ILogger<ImportRunner> logger)
{
    public Task<bool> RunAsync(string source,
        Func<string, SourceLease, CancellationToken, Task<bool>> import, CancellationToken cancellationToken,
        string changedOutcome = "succeeded", bool logException = true) =>
        RunWithOutcomeAsync(source, async (runId, lease, token) =>
            await import(runId, lease, token) ? "unchanged" : changedOutcome, cancellationToken, logException);

    public async Task<bool> RunWithOutcomeAsync(string source,
        Func<string, SourceLease, CancellationToken, Task<string>> import, CancellationToken cancellationToken,
        bool logException = true, bool preserveEntrepriseDelay = false)
    {
        var runId = Guid.NewGuid().ToString("N");
        var start = clock.GetUtcNow();
        using var activity = Telemetry.Activities.StartActivity("ingestion.run");
        activity?.SetTag("ingestion.source", source);
        activity?.SetTag("ingestion.run.id", runId);
        activity?.SetTag("ingestion.connector.version", "1");
        var lease = await graph.AcquireAsync(source, runId, start.ToString("O"), cancellationToken);
        if (lease is null)
        {
            logger.LogWarning("Import {Source} déjà en cours", source);
            return false;
        }

        logger.LogInformation("Début de l’import {Source} {ImportId}", source, runId);
        var status = "failed";
        try
        {
            status = await import(runId, lease, cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            status = cancellationToken.IsCancellationRequested ? "cancelled" : "failed";
            var reason = exception.GetType().Name;
            activity?.SetStatus(ActivityStatusCode.Error, reason);
            if (exception is HttpRequestException or TimeoutException)
            {
                Telemetry.ProviderErrors.Add(1, new KeyValuePair<string, object?>("source", source));
            }

            logger.LogError(logException ? exception : null, "Import {Source} {ImportId} {Status} ({ErrorCategory})",
                source, runId, status, reason);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await graph.FailAsync(source, runId, status, reason, clock.GetUtcNow().ToString("O"), cleanup.Token);
            if (preserveEntrepriseDelay && exception is EntrepriseRetryAfterException)
                throw;
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            activity?.SetTag("ingestion.status", status);
            var tags = new TagList { { "source", source }, { "status", status } };
            Telemetry.Imports.Add(1, tags);
            Telemetry.ImportDuration.Record((clock.GetUtcNow() - start).TotalSeconds, tags);
        }
    }

    public static void Count(string source, string outcome, int count) =>
        Telemetry.Records.Add(count, new TagList { { "source", source }, { "outcome", outcome } });
}
