using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class AssembleeImport(
    AssembleeConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<AssembleeImport> logger)
{
    internal const string MandateDocumentSuffix = ":mandates-v5";
    internal const string ArchiveDocumentSuffix = ":mandates-v1";
    private static readonly string[] MandateDocumentSuffixes = [MandateDocumentSuffix, ":mandates-v4", ":mandates-v3"];

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        RunAsync(AssembleeConnector.Source, cancellationToken);

    public Task<bool> RunArchiveAsync(CancellationToken cancellationToken) =>
        RunAsync(AssembleeConnector.ArchiveSource, cancellationToken);

    private Task<bool> RunAsync(string source, CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            var historical = source == AssembleeConnector.ArchiveSource;
            var suffix = historical ? ArchiveDocumentSuffix : MandateDocumentSuffix;
            var raw = historical ? await connector.ReadArchiveAsync(token) : await connector.ReadAsync(token);
            var snapshot = new ParliamentaryMandates(raw.Document with { Id = raw.Document.Id + suffix },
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
                if (historical || previousSuffix is not null)
                {
                    ParliamentarySnapshot.ValidateDates(snapshot.Document, lease, snapshot.ExportLastModified,
                        knownPayload: previousSuffix is not null && previousSuffix != suffix &&
                            previousDocumentId == raw.Document.Id + previousSuffix);
                }

                if (snapshot.Mandates.Count < Math.Max(1_000, lease.Records * 0.8))
                {
                    throw new InvalidDataException("La couverture des mandats de l’Assemblée est anormalement réduite.");
                }
            }

            var unchanged = snapshot.Document.Id == lease.AcceptedDocumentId;
            if (!unchanged)
            {
                await graph.WriteParliamentaryMandatesAsync(source, runId, snapshot, token);
                if (!historical)
                {
                    await graph.WriteParliamentaryCollaborationsAsync(source, runId, snapshot.Document, raw.Collaborations, token);
                }
            }

            await graph.AcceptParliamentaryMandatesAsync(source, runId, snapshot, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(source, "received", snapshot.Received);
            ImportRunner.Count(source, "rejected", snapshot.Rejected);
            logger.LogInformation("Import {Source} {ImportId}. {Actors} acteurs, {Bodies} organes, {Mandates} mandats et {Collaborations} collaborations observées",
                source, runId, snapshot.Actors.Count, snapshot.Bodies.Count, snapshot.Mandates.Count, raw.Collaborations.Count);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
