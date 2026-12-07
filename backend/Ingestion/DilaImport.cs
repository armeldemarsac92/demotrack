using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class DilaImport(
    DilaConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<DilaImport> logger)
{
    private const string Source = DilaConnector.Source;
    internal const string MappingVersion = "2";

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var snapshot = await connector.ReadAsync(token);
            snapshot = snapshot with { Document = snapshot.Document with { Id = $"{snapshot.Document.Id}:v{MappingVersion}" } };
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                Validate(snapshot, lease);
            }

            var unchanged = lease.AcceptedDocumentId == snapshot.Document.Id;
            if (!unchanged)
            {
                await graph.WriteDilaAsync(runId, snapshot, token);
            }

            await graph.AcceptDilaSnapshotAsync(runId, snapshot, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "received", snapshot.Received);
            ImportRunner.Count(Source, "rejected", snapshot.Rejected);
            ImportRunner.Count(Source, "identity_unresolved", snapshot.Positions.Count);
            ImportRunner.Count(Source, "duplicate", snapshot.Duplicates);
            ImportRunner.Count(Source, "contradictory_identifiers", snapshot.ContradictoryIdentifiers);
            logger.LogInformation(
                "Observation {Source} {ImportId}. Export {Filename}, {Organizations} services, {Positions} affectations, {Links} liens, {Rejected} rejetés, {Duplicates} doublons, inchangée {Unchanged}",
                Source, runId, snapshot.Document.Filename, snapshot.Organizations.Count,
                snapshot.Positions.Count, snapshot.Hierarchy.Count, snapshot.Rejected, snapshot.Duplicates, unchanged);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");

    private static void Validate(DilaSnapshot snapshot, SourceLease lease)
    {
        if (snapshot.Organizations.Count < Math.Max(1_000, lease.Organizations * 0.8) ||
            snapshot.Positions.Count < Math.Max(1, lease.Positions * 0.8) ||
            snapshot.Hierarchy.Count < Math.Max(1, lease.Links * 0.8))
        {
            throw new InvalidDataException("La couverture DILA est anormalement réduite.");
        }

        if (string.CompareOrdinal(snapshot.Document.PublishedAt, lease.LatestObservedPublishedAt) < 0)
        {
            throw new InvalidDataException("L’export DILA est antérieur à la dernière photographie validée.");
        }
    }
}
