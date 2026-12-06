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
            foreach (var snapshot in snapshots)
            {
                await graph.WriteWikidataCandidatesAsync(runId, snapshot, token);
            }

            var count = snapshots.Sum(snapshot => snapshot.Statements.Count);
            await graph.CompleteInternalImportAsync(Source, runId, snapshots.Select(snapshot => snapshot.Document.Id).ToArray(),
                count, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "needs_review", count);
            logger.LogInformation("Import {Source} {ImportId}. {Candidates} déclarations conservées pour vérification", Source, runId, count);
            return false;
        }, cancellationToken);
}
