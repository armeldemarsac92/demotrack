using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class JorfImport(
    JorfConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<JorfImport> logger)
{
    private const string Source = JorfConnector.Source;

    public Task<bool> RunAsync(string archiveName, CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, _, token) =>
        {
            if (archiveName.StartsWith("JORF_", StringComparison.Ordinal) && !await graph.HasJorfStockAsync(token))
            {
                throw new InvalidOperationException("Intégrer d’abord le dernier stock officiel avec import jorf stock.");
            }

            var snapshot = await connector.ReadAsync(archiveName, token);
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                if (snapshot.Texts == 0 || snapshot.Articles == 0)
                {
                    throw new InvalidDataException("Le flux JORF n’a fourni aucun document exploitable.");
                }
            }

            if (!await graph.IsAcceptedJorfArchiveAsync(snapshot.Document.Id, token))
            {
                await graph.WriteJorfAsync(runId, snapshot, token);
            }

            var unchanged = await graph.AcceptJorfArchiveAsync(runId, snapshot, clock.GetUtcNow().ToString("O"), token);
            var facts = snapshot.Acts.Sum(act => act.Facts.Count);
            ImportRunner.Count(Source, "received", snapshot.Texts + snapshot.Articles);
            ImportRunner.Count(Source, "identity_unresolved", facts);
            var coverage = snapshot.Stock is { } stock
                ? FormattableString.Invariant($" ({stock.Selector}, {stock.Start:yyyy-MM-dd} au {stock.End:yyyy-MM-dd})")
                : "";
            logger.LogInformation(
                "Import {Source} {ImportId}. Archive {Filename}{StockCoverage}, {Texts} textes, {Articles} articles, {Acts} actes, {Facts} mesures retenues, archive inchangée {Unchanged}",
                Source, runId, snapshot.Document.Filename, coverage, snapshot.Texts, snapshot.Articles, snapshot.Acts.Count, facts, unchanged);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
