using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class EntrepriseImport(
    EntrepriseConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock)
{
    public Task<bool> RunAsync(string siren, CancellationToken cancellationToken) =>
        runner.RunAsync(EntrepriseConnector.Source, async (runId, _, token) =>
        {
            using var activity = Telemetry.Activities.StartActivity("enrichment.organization");
            if (!await graph.HasDocumentedSirenAsync(siren, token))
            {
                throw new InvalidOperationException("Le SIREN doit être rattaché à un organisme dans une source publiée.");
            }

            var entry = await connector.ReadAsync(siren, token)
                ?? throw new InvalidDataException("Aucune unité légale éligible ne correspond exactement à ce SIREN.");
            var unchanged = await graph.IsImportedDocumentAsync(entry.Document.Id, token);
            await graph.WriteEntrepriseAsync(runId, entry, token);
            await graph.CompleteEntrepriseAsync(runId, entry.Document.Id, unchanged, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(EntrepriseConnector.Source, "valid", 1);
            return unchanged;
        }, cancellationToken);
}
