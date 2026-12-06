using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class WikidataImport(
    WikidataConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<WikidataImport> logger)
{
    private const string Source = WikidataConnector.Source;

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, _, token) =>
        {
            if (!await graph.HasCurrentBiographySnapshotAsync(token))
            {
                throw new InvalidOperationException("La collecte Wikidata attend les premières notices biographiques publiées.");
            }

            var snapshots = await connector.ReadAsync(token);
            var unchanged = await graph.AcceptWikidataEvidenceAsync(runId, snapshots, clock.GetUtcNow().ToString("O"), token);
            var count = snapshots.Sum(snapshot => snapshot.Statements.Count);
            ImportRunner.Count(Source, "needs_review", count);
            logger.LogInformation("Import {Source} {ImportId}. {Candidates} déclarations validées pour examen", Source, runId, count);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
