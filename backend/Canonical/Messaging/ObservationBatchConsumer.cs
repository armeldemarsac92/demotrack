using Demotrack.Canonical.Knowledge;
using MassTransit;

namespace Demotrack.Canonical.Messaging;

internal sealed class ObservationBatchConsumer(IdentityProjection projection) : IConsumer<ObservationBatchAccepted>
{
    public Task Consume(ConsumeContext<ObservationBatchAccepted> context)
    {
        var generation = context.Headers.Get<long>(ObservationBatchAccepted.GenerationHeader);
        // Legacy deliveries still report errors against generation zero.
        context.ReceiveContext.GetOrAddPayload(() => new ObservationProjectionDelivery(
            context.Message, generation ?? 0, context.CancellationToken));
        return projection.ProjectAsync(context.Message, context.CancellationToken, generation);
    }
}
