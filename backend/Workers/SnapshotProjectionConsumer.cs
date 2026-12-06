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
        if (message.Source is not (DilaConnector.Source or HatvpConnector.Source or
            AssembleeConnector.Source or SenatConnector.Source or AssembleeVotes.Source or SenatVotes.Source or
            AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource))
        {
            throw new InvalidDataException("La projection de photographies ne reconnaît pas cette source.");
        }
        using var activity = Telemetry.Activities.StartActivity($"projection.{message.Source}");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("event.id", message.EventId);
        activity?.SetTag("source.document.id", message.SourceDocumentId);
        var outcome = await graph.ProjectSnapshotAsync(message, clock.GetUtcNow().ToString("O"), context.CancellationToken);
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection {Source} de l’événement {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.Source.ToUpperInvariant(), message.EventId, message.AggregateSequence, outcome);
    }
}
