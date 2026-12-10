namespace Demotrack.Canonical;

internal sealed class NominalEvidenceRecheckWorker(
    CanonicalMaintenance maintenance, ILogger<NominalEvidenceRecheckWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            try
            {
                processed = await maintenance.RecheckStoredNominalEvidenceAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Cycle de réexamen des preuves de nomination interrompu ({ErrorType}).",
                    error.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(processed ? 1 : 10), stoppingToken);
        }
    }
}
