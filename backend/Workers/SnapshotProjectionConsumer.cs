using Demotrack.Events;
using Demotrack.Graph;
using Demotrack.Ingestion;
using MassTransit;

namespace Demotrack.Workers;

internal sealed class SnapshotProjectionConsumer(GraphStore graph, ProjectionDelivery delivery, TimeProvider clock,
    IConfiguration configuration, ILogger<SnapshotProjectionConsumer> logger)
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
        var outcome = await delivery.RunAsync(message.EventId, (timeout, token) => message.Source switch
        {
            JorfConnector.Source => graph.ProjectJorfArchiveAsync(message, now, token, timeout: timeout),
            DecpConnector.Source => graph.ProjectDecpSnapshotAsync(message, now, token, timeout: timeout),
            EntrepriseConnector.Source => graph.ProjectEntrepriseSnapshotAsync(message, now, token, timeout: timeout),
            WikidataConnector.Source or CadaConnector.Source => graph.ProjectInternalEvidenceAsync(message, now, token, timeout: timeout),
            EthicsConnector.Source or RecusalConnector.Source or PreventionImport.ArchiveSource =>
                graph.ProjectPreventionAsync(message, now, token, timeout: timeout),
            SenatAgasConnector.Source when configuration.GetValue<bool>(SenatAgasConnector.EnabledKey) =>
                graph.ProjectSnapshotAsync(message, now, token, timeout: timeout),
            SenatAgasConnector.Source => throw new InvalidOperationException("La qualification interne AGAS est désactivée."),
            DilaConnector.Source or HatvpConnector.Source or LobbyingConnector.Source or BiographyConnector.Source or EcologieBiographyConnector.Source
                or BercyBiographyConnector.Source
                or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source
                or AssembleeVotes.Source or SenatVotes.Source
                or AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource =>
                graph.ProjectSnapshotAsync(message, now, token, timeout: timeout),
            _ => throw new InvalidDataException("La projection de photographies ne reconnaît pas cette source.")
        }, context.CancellationToken);
        activity?.SetTag("outcome", outcome);
        logger.LogInformation("Projection {Source} de l’événement {EventId}, séquence {Sequence}, résultat {Outcome}",
            message.Source.ToUpperInvariant(), message.EventId, message.AggregateSequence, outcome);
    }
}
