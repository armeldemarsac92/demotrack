using Demotrack.Events;
using Demotrack.Graph;
using Demotrack.Ingestion;
using MassTransit;

namespace Demotrack.Workers;

internal sealed class SnapshotProjectionConsumer(GraphStore graph, TimeProvider clock, IConfiguration configuration,
    ILogger<SnapshotProjectionConsumer> logger)
    : IConsumer<SourceSnapshotValidated>
{
    public async Task Consume(ConsumeContext<SourceSnapshotValidated> context)
    {
        var message = context.Message;
        using var activity = Telemetry.Activities.StartActivity($"projection.{message.Source}");
        activity?.SetTag("source", message.Source);
        activity?.SetTag("event.id", message.EventId);
        activity?.SetTag("source.document.id", message.SourceDocumentId);
        var now = clock.GetUtcNow().ToString("O");
        var outcome = message.Source switch
        {
            JorfConnector.Source => await graph.ProjectJorfArchiveAsync(message, now, context.CancellationToken),
            DecpConnector.Source => await graph.ProjectDecpSnapshotAsync(message, now, context.CancellationToken),
            EntrepriseConnector.Source => await graph.ProjectEntrepriseSnapshotAsync(message, now, context.CancellationToken),
            WikidataConnector.Source or CadaConnector.Source => await graph.ProjectInternalEvidenceAsync(message, now, context.CancellationToken),
            EthicsConnector.Source or RecusalConnector.Source or PreventionImport.ArchiveSource =>
                await graph.ProjectPreventionAsync(message, now, context.CancellationToken),
            SenatAgasConnector.Source when configuration.GetValue<bool>(SenatAgasConnector.EnabledKey) =>
                await graph.ProjectSnapshotAsync(message, now, context.CancellationToken),
            SenatAgasConnector.Source => throw new InvalidOperationException("La qualification interne AGAS est désactivée."),
            DilaConnector.Source or HatvpConnector.Source or LobbyingConnector.Source or BiographyConnector.Source or EcologieBiographyConnector.Source
                or AssembleeConnector.Source or SenatConnector.Source or AssembleeVotes.Source or SenatVotes.Source
                or AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource =>
                await graph.ProjectSnapshotAsync(message, now, context.CancellationToken),
            _ => throw new InvalidDataException("La projection de photographies ne reconnaît pas cette source.")
        };
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection {Source} de l’événement {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.Source.ToUpperInvariant(), message.EventId, message.AggregateSequence, outcome);
    }
}
