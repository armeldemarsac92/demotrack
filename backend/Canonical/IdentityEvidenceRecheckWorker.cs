namespace Demotrack.Canonical;

internal sealed class IdentityEvidenceRecheckWorker(
    CanonicalMaintenance maintenance, ILogger<IdentityEvidenceRecheckWorker> logger) : BackgroundService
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
            try
            {
                processed |= await maintenance.RecheckNamedDocumentCitationAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Cycle de réexamen des citations d’avis interrompu ({ErrorType}).",
                    error.GetType().Name);
            }
            try
            {
                processed |= await maintenance.RunRegistryFollowupAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Cycle de suivi du registre interrompu ({ErrorType}).",
                    error.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(processed ? 1 : 10), stoppingToken);
        }
    }
}
