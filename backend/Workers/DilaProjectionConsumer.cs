using Demotrack.Events;
using Demotrack.Graph;
using MassTransit;

namespace Demotrack.Workers;

internal sealed class DilaProjectionConsumer(GraphStore graph, TimeProvider clock, ILogger<DilaProjectionConsumer> logger)
    : IConsumer<SourceSnapshotValidated>
{
    public async Task Consume(ConsumeContext<SourceSnapshotValidated> context)
    {
        var message = context.Message;
        if (message.Source != "dila")
        {
            throw new InvalidDataException("La projection d’annuaire ne reconnaît pas cette source.");
        }
        using var activity = Telemetry.Activities.StartActivity("projection.dila");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("event.id", message.EventId);
        activity?.SetTag("source.document.id", message.SourceDocumentId);
        var outcome = await graph.ProjectDilaSnapshotAsync(message.EventId, message.SourceDocumentId,
            message.AggregateSequence, clock.GetUtcNow().ToString("O"), context.CancellationToken);
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection DILA de l’événement {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.EventId, message.AggregateSequence, outcome);
    }
}
