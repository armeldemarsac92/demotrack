using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class SenatImport(
    SenatConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<SenatImport> logger)
{
    internal const string MandateDocumentSuffix = ":mandates-v2";
    private const string Source = SenatConnector.Source;

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var raw = await connector.ReadAsync(token);
            var snapshot = new ParliamentaryMandates(raw.Document with { Id = raw.Document.Id + MandateDocumentSuffix },
                raw.Actors.Select(actor => new ParliamentaryActor(actor.ExternalId, $"{actor.GivenName} {actor.FamilyName}", actor.Locator)).ToArray(),
                raw.Bodies.Select(body => new ParliamentaryBody(body.ExternalId, body.Name, body.Type, body.Locator)).ToArray(),
                raw.Mandates.Select(mandate => new ParliamentaryMandate(mandate.ExternalId, mandate.ActorId, mandate.BodyId,
                    mandate.Title, mandate.StartsAt, mandate.EndsAt, null, mandate.ElectedAt, mandate.Status, mandate.Locator)).ToArray(),
                raw.Received, raw.Excluded, raw.Rejected);
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                ParliamentarySnapshot.ValidateDates(snapshot.Document, lease, snapshot.ExportLastModified);
                if (snapshot.Mandates.Count < Math.Max(1_000, lease.Records * 0.8))
                {
                    throw new InvalidDataException("La couverture des mandats du Sénat est anormalement réduite.");
                }
            }

            var unchanged = snapshot.Document.Id == lease.AcceptedDocumentId;
            if (!unchanged)
            {
                await graph.WriteParliamentaryMandatesAsync(Source, runId, snapshot, token);
            }

            await graph.AcceptParliamentaryMandatesAsync(Source, runId, snapshot, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "received", snapshot.Received);
            ImportRunner.Count(Source, "rejected", snapshot.Rejected);
            logger.LogInformation("Import {Source} {ImportId}. {Actors} acteurs, {Bodies} organes et {Mandates} mandats",
                Source, runId, snapshot.Actors.Count, snapshot.Bodies.Count, snapshot.Mandates.Count);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
