using Demotrack.Events;
using Demotrack.Graph;
using Demotrack.Ingestion;
using MassTransit;

namespace Demotrack.Workers;

internal sealed class SnapshotProjectionConsumer(GraphStore graph, TimeProvider clock, ILogger<SnapshotProjectionConsumer> logger)
    : IConsumer<SourceSnapshotValidated>
{
    public async Task Consume(ConsumeContext<SourceSnapshotValidated> context)
    {
        var message = context.Message;
        if (message.Source is not (DilaConnector.Source or HatvpConnector.Source or EthicsConnector.Source or RecusalConnector.Source))
        {
            throw new InvalidDataException("La projection de photographies ne reconnaît pas cette source.");
        }
        using var activity = Telemetry.Activities.StartActivity($"projection.{message.Source}");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("event.id", message.EventId);
        activity?.SetTag("source.document.id", message.SourceDocumentId);
        var now = clock.GetUtcNow().ToString("O");
        var outcome = message.Source is EthicsConnector.Source or RecusalConnector.Source
            ? await graph.ProjectPreventionAsync(message, now, context.CancellationToken)
            : await graph.ProjectSnapshotAsync(message, now, context.CancellationToken);
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection {Source} de l’événement {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.Source.ToUpperInvariant(), message.EventId, message.AggregateSequence, outcome);
    }
}
