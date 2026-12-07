using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class AssembleeImport(
    AssembleeConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<AssembleeImport> logger)
{
    internal const string MandateDocumentSuffix = ":mandates-v5";
    private static readonly string[] MandateDocumentSuffixes = [MandateDocumentSuffix, ":mandates-v4", ":mandates-v3"];
    private const string Source = AssembleeConnector.Source;

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var raw = await connector.ReadAsync(token);
            var snapshot = new ParliamentaryMandates(raw.Document with { Id = raw.Document.Id + MandateDocumentSuffix },
                raw.Actors.Select(actor => new ParliamentaryActor(actor.ExternalId, $"{actor.GivenName} {actor.FamilyName}",
                    actor.Locator, actor.DeclaredProfession, actor.ProfessionLocator)).ToArray(),
                raw.Bodies.Select(body => new ParliamentaryBody(body.ExternalId, body.Name, body.Type, body.Locator)).ToArray(),
                raw.Mandates.Select(mandate => new ParliamentaryMandate(mandate.ExternalId, mandate.ActorId, mandate.BodyId,
                    mandate.Title, mandate.StartsAt, mandate.EndsAt, mandate.PublishedAt, null, null, mandate.Locator)).ToArray(),
                raw.Received, raw.Excluded, raw.Rejected, raw.VersionUpdatedAt);
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                // AMO40 and AMO20 publish independently. Compare dates within the AMO20 series.
                var previousDocumentId = lease.AcceptedDocumentId ?? lease.CurrentDocumentId;
                var previousSuffix = MandateDocumentSuffixes.FirstOrDefault(suffix =>
                    previousDocumentId?.EndsWith(suffix, StringComparison.Ordinal) == true);
                if (previousSuffix is not null)
                {
                    ParliamentarySnapshot.ValidateDates(snapshot.Document, lease, snapshot.ExportLastModified,
                        knownPayload: previousSuffix != MandateDocumentSuffix && previousDocumentId == raw.Document.Id + previousSuffix);
                }

                if (snapshot.Mandates.Count < Math.Max(1_000, lease.Records * 0.8))
                {
                    throw new InvalidDataException("La couverture des mandats de l’Assemblée est anormalement réduite.");
                }
            }

            var unchanged = snapshot.Document.Id == lease.AcceptedDocumentId;
            if (!unchanged)
            {
                await graph.WriteParliamentaryMandatesAsync(Source, runId, snapshot, token);
                await graph.WriteParliamentaryCollaborationsAsync(Source, runId, snapshot.Document, raw.Collaborations, token);
            }

            await graph.AcceptParliamentaryMandatesAsync(Source, runId, snapshot, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "received", snapshot.Received);
            ImportRunner.Count(Source, "rejected", snapshot.Rejected);
            logger.LogInformation("Import {Source} {ImportId}. {Actors} acteurs, {Bodies} organes, {Mandates} mandats et {Collaborations} collaborations observées",
                Source, runId, snapshot.Actors.Count, snapshot.Bodies.Count, snapshot.Mandates.Count, raw.Collaborations.Count);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
