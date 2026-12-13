using MassTransit;
using Npgsql;

namespace Demotrack.Canonical.Messaging;

internal sealed record ObservationProjectionDelivery(
    ObservationBatchAccepted Message, long Generation, CancellationToken CancellationToken);

internal sealed class ObservationProjectionErrorFilter(
    PostgreSqlOutbox outbox, ILogger<ObservationProjectionErrorFilter> logger) : IFilter<ExceptionReceiveContext>
{
    public void Probe(ProbeContext context) => context.CreateFilterScope("observationProjectionError");

    public async Task Send(ExceptionReceiveContext context, IPipe<ExceptionReceiveContext> next)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.TryGetPayload<ObservationProjectionDelivery>(out var delivery))
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                context.CancellationToken, delivery.CancellationToken);
            var firstWriteFailure = true;
            // Hold the original delivery while recording the outcome of its exhausted projection attempts.
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    await outbox.RecordProjectionFailureAsync(delivery.Message, delivery.Generation, cancellation.Token);
                    break;
                }
                catch (NpgsqlException)
                {
                    if (firstWriteFailure)
                    {
                        logger.LogWarning("Nouvelle tentative d’enregistrement de l’échec de projection pour l’événement {EventId}",
                            delivery.Message.EventId);
                        firstWriteFailure = false;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token);
                }
            }
        }

        await next.Send(context);
    }
}
