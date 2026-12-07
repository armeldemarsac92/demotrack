using Demotrack.Events;
using Demotrack.Graph;
using MassTransit;

namespace Demotrack.Workers;

internal sealed class IdentityProjectionConsumer(GraphStore graph, ProjectionDelivery delivery, TimeProvider clock,
    ILogger<IdentityProjectionConsumer> logger)
    : IConsumer<PersonIdentityChange>
{
    public async Task Consume(ConsumeContext<PersonIdentityChange> context)
    {
        var message = context.Message;
        using var activity = Telemetry.Activities.StartActivity("projection.identity");
        activity?.SetTag("event.id", message.EventId);
        var outcome = await delivery.RunAsync(message.EventId, (timeout, token) => graph.ProjectCanonicalIdentityAsync(
            message.EventId, message.CanonicalId, message.AggregateSequence, clock.GetUtcNow().ToString("O"), token, timeout: timeout),
            context.CancellationToken);
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection de l’identité {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.EventId, message.AggregateSequence, outcome);
    }
}
