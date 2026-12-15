using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class SenatAgasImport(
    SenatAgasConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<SenatAgasImport> logger)
{
    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(SenatAgasConnector.Source, async (runId, lease, token) =>
        {
            var snapshot = await connector.ReadAsync(token);
            var edition = snapshot.Edition.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.CompareOrdinal(edition, lease.LatestObservedPublishedAt) < 0)
                throw new InvalidDataException("L’édition AGAS a reculé.");

            var document = new SourceDocument(snapshot.DocumentId,
                "Sénat", "Liste des collaborateurs par sénateur (AGAS)", edition, SenatAgasConnector.PdfUrl,
                "Liste des collaborateurs par sénateur (AGAS)", snapshot.AcquiredAt.ToString("O"), edition,
                "liste_senateurs_collaborateurs.pdf", "Réutilisation publique à vérifier", snapshot.PdfSha256);
            var unchanged = lease.AcceptedDocumentId == document.Id;
            await graph.WriteDocumentAsync(SenatAgasConnector.Source, runId, document, token);
            var valid = await graph.AcceptSenatAgasAsync(runId, document, snapshot, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(SenatAgasConnector.Source, "received", snapshot.Rows.Count);
            ImportRunner.Count(SenatAgasConnector.Source, "unresolved", snapshot.Rows.Count - valid);
            logger.LogInformation("Édition AGAS {Edition}. {Rows} lignes, {Qualified} candidatures internes, {Unresolved} non retenues",
                edition, snapshot.Rows.Count, valid, snapshot.Rows.Count - valid);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted", logException: false);
}
