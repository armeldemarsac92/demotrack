using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class InternalDocumentImport(
    CadaConnector cada, InpiConnector inpi, EntrepriseConnector enterprises, GraphStore graph, ImportRunner runner,
    TimeProvider clock, ILogger<InternalDocumentImport> logger)
{
    public Task<bool> ReadCadaAsync(string manifestPath, string documentPath, CancellationToken cancellationToken) =>
        runner.RunAsync(CadaConnector.Source, async (runId, _, token) =>
        {
            var submission = await cada.ReadAsync(manifestPath, documentPath, token);
            await graph.WriteCadaAsync(runId, submission, token);
            await graph.CompleteInternalImportAsync(CadaConnector.Source, runId, [submission.Document.Id],
                submission.Assertions.Count, clock.GetUtcNow().ToString("O"), token);
            logger.LogInformation("Import CADA {ImportId}. {Assertions} assertions en attente de vérification",
                runId, submission.Assertions.Count);
            return false;
        }, cancellationToken);

    public Task<bool> ReadInpiAsync(string siren, CancellationToken cancellationToken) =>
        runner.RunAsync(InpiConnector.Source, async (runId, _, token) =>
        {
            if (!await graph.HasDocumentedSirenAsync(siren, token))
            {
                throw new InvalidOperationException("Le SIREN doit être rattaché à un organisme dans une source publiée.");
            }

            var scoped = await enterprises.ReadAsync(siren, token)
                ?? throw new InvalidDataException("Aucune unité légale éligible ne correspond à ce SIREN.");
            var result = await inpi.ReadAsync(scoped, new HashSet<string>(), token);
            if (result.Company is not { } company)
            {
                throw new InvalidOperationException($"Le RNE n’a pas fourni de donnée éligible ({result.Status}).");
            }

            await graph.WriteInpiAsync(runId, company, token);
            await graph.CompleteInternalImportAsync(InpiConnector.Source, runId, [company.Document.Id],
                1, clock.GetUtcNow().ToString("O"), token);
            return false;
        }, cancellationToken);
}
