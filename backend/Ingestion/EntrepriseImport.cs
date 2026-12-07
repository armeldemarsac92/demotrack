using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class EntrepriseImport(
    EntrepriseConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock,
    ILogger<EntrepriseImport> logger)
{
    public Task<bool> RunAsync(string siren, CancellationToken token) => ImportAsync(siren, token, automatic: false);

    public Task<bool> CheckAsync(string siren, CancellationToken token) => ImportAsync(siren, token, automatic: true);

    private async Task<bool> ImportAsync(string siren, CancellationToken cancellationToken, bool automatic)
    {
        string? outcome = null;
        var completed = await runner.RunWithOutcomeAsync(EntrepriseConnector.Source, async (runId, _, token) =>
        {
            using var activity = Telemetry.Activities.StartActivity("enrichment.organization");
            if (!await graph.HasDocumentedSirenAsync(siren, token))
            {
                throw new InvalidOperationException("Le SIREN doit être rattaché à un organisme dans une source publiée.");
            }

            var entry = await connector.ObserveAsync(siren, token)
                ?? throw new InvalidDataException("Aucune unité légale éligible ne correspond exactement à ce SIREN.");
            var now = clock.GetUtcNow().ToString("O");
            outcome = entry.Outcome;
            if (outcome == EntrepriseObservation.NoResult)
            {
                await graph.RecordEntrepriseNoResultAsync(runId, siren, now, token);
                ImportRunner.Count(EntrepriseConnector.Source, outcome, 1);
                return outcome;
            }

            var unchanged = await graph.AcceptEntrepriseSnapshotAsync(runId, entry, now, token);
            ImportRunner.Count(EntrepriseConnector.Source, outcome == EntrepriseObservation.OutsideScope ? outcome : "valid", 1);
            return unchanged ? "unchanged" : "accepted";
        }, cancellationToken, preserveEntrepriseDelay: automatic);

        if (completed && !automatic && outcome is EntrepriseObservation.NoResult or EntrepriseObservation.OutsideScope)
        {
            logger.LogWarning("Aucune unité légale éligible ne correspond exactement à ce SIREN ({Outcome}).", outcome);
            return false;
        }
        return completed;
    }
}
