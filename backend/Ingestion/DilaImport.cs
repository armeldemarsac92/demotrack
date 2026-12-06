using System.Diagnostics;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class DilaImport(
    DilaConnector connector, GraphStore graph, TimeProvider clock, ILogger<DilaImport> logger)
{
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid().ToString("N");
        const string source = DilaConnector.Source;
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
            var snapshot = await connector.ReadAsync(cancellationToken);
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                Validate(snapshot, lease);
            }

            var unchanged = lease.CurrentDocumentId == snapshot.Document.Id;
            if (!unchanged)
            {
                await graph.WriteDilaAsync(runId, snapshot, cancellationToken);
            }

            await graph.CompleteDilaAsync(runId, snapshot, unchanged, clock.GetUtcNow().ToString("O"), cancellationToken);
            status = unchanged ? "unchanged" : "succeeded";
            CountRecords(source, "received", snapshot.Received);
            CountRecords(source, "rejected", snapshot.Rejected);
            CountRecords(source, "identity_unresolved", snapshot.Positions.Count);
            CountRecords(source, "duplicate", snapshot.Duplicates);
            logger.LogInformation(
                "Import {Source} {ImportId} {Status}. Export {Filename}, {Received} reçus, {Organizations} services, {Positions} affectations, {Links} liens, {Rejected} rejetés, {Duplicates} doublons",
                source, runId, status, snapshot.Document.Filename, snapshot.Received, snapshot.Organizations.Count,
                snapshot.Positions.Count, snapshot.Hierarchy.Count, snapshot.Rejected, snapshot.Duplicates);
            return true;
        }
        catch (Exception exception)
        {
            status = cancellationToken.IsCancellationRequested ? "cancelled" : "failed";
            var reason = exception.GetType().Name;
            activity?.SetStatus(ActivityStatusCode.Error, reason);
            if (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                Telemetry.ProviderErrors.Add(1, new KeyValuePair<string, object?>("source", source));
            }

            logger.LogError(exception, "Import {Source} {ImportId} {Status} ({ErrorCategory})", source, runId, status, reason);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await graph.FailAsync(source, runId, status, reason, clock.GetUtcNow().ToString("O"), cleanup.Token);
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

    private static void CountRecords(string source, string outcome, int count) =>
        Telemetry.Records.Add(count, new TagList { { "source", source }, { "outcome", outcome } });

    private static void Validate(DilaSnapshot snapshot, SourceLease lease)
    {
        if (snapshot.Organizations.Count < Math.Max(1_000, lease.Organizations * 0.8) ||
            snapshot.Positions.Count < Math.Max(1, lease.Positions * 0.8) ||
            snapshot.Hierarchy.Count < Math.Max(1, lease.Links * 0.8))
        {
            throw new InvalidDataException("La couverture DILA est anormalement réduite.");
        }

        if (string.CompareOrdinal(snapshot.Document.PublishedAt, lease.PublishedAt) < 0)
        {
            throw new InvalidDataException("L’export DILA est antérieur à la photographie publiée.");
        }
    }
}

internal sealed class DailyImports(
    DilaImport dila, HatvpImport hatvp, IConfiguration configuration, ILogger<DailyImports> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var enabled = new List<(string Source, Func<CancellationToken, Task<bool>> Run)>();
        if (configuration.GetValue<bool>("Imports:DilaDaily"))
        {
            enabled.Add((DilaConnector.Source, dila.RunAsync));
        }

        if (configuration.GetValue<bool>("Imports:HatvpDaily"))
        {
            enabled.Add((HatvpConnector.Source, hatvp.RunAsync));
        }

        if (enabled.Count == 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            foreach (var import in enabled)
            {
                try
                {
                    await import.Run(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Le traitement {Source} a été interrompu avant sa clôture", import.Source);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
