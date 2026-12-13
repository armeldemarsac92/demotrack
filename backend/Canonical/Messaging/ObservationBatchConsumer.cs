using Demotrack.Canonical.Knowledge;
using MassTransit;

namespace Demotrack.Canonical.Messaging;

internal sealed class ObservationBatchConsumer(IdentityProjection projection) : IConsumer<ObservationBatchAccepted>
{
    public Task Consume(ConsumeContext<ObservationBatchAccepted> context) =>
        projection.ProjectAsync(context.Message, context.CancellationToken,
            context.Headers.Get<long>(ObservationBatchAccepted.GenerationHeader));
}
