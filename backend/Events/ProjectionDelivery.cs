using Demotrack.Graph;

namespace Demotrack.Events;

internal sealed class ProjectionDelivery(GraphStore graph, IConfiguration configuration, ILogger<ProjectionDelivery> logger)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(30);
    private readonly TimeSpan timeout = ReadTimeout(configuration);

    public async Task<string> RunAsync(Guid eventId, Func<TimeSpan, CancellationToken, Task<string>> project, CancellationToken token)
    {
        var claimId = await graph.ClaimProjectionAsync(eventId, Lease, token);
        if (claimId is null) return "skipped";

        using var projection = CancellationTokenSource.CreateLinkedTokenSource(token);
        projection.CancelAfter(timeout);
        var renewal = RenewAsync(eventId, claimId, projection);
        try
        {
            var outcome = await project(timeout, projection.Token);
            await graph.FinishProjectionAsync(eventId, claimId, failure: null, token);
            return outcome;
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            try
            {
                await graph.FinishProjectionAsync(eventId, claimId, exception.GetType().Name, token);
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Écriture de l’échec de projection {EventId} interrompue ({ExceptionType})",
                    eventId, failure.GetType().Name);
            }
            throw;
        }
        finally
        {
            await projection.CancelAsync();
            await renewal;
        }
    }

    private static TimeSpan ReadTimeout(IConfiguration configuration)
    {
        var seconds = configuration.GetValue("ProjectionRecovery:TimeoutSeconds", 1800);
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 86400);
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task RenewAsync(Guid eventId, string claimId, CancellationTokenSource projection)
    {
        using var timer = new PeriodicTimer(RenewalInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(projection.Token))
            {
                if (!await graph.RenewProjectionAsync(eventId, claimId, Lease, projection.Token)) break;
            }
        }
        catch (OperationCanceledException) when (projection.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Renouvellement du bail de projection {EventId} interrompu ({ExceptionType})",
                eventId, exception.GetType().Name);
        }

        await projection.CancelAsync();
    }
}
