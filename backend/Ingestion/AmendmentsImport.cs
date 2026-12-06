using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class AmendmentsImport(
    AmendmentsConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<AmendmentsImport> logger)
{
    public Task<bool> RunAsync(string source, CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            var isAssembly = source == AmendmentsConnector.AssembleeSource;
            var actorSource = isAssembly ? AssembleeConnector.Source : SenatConnector.Source;
            var actorDocumentId = await graph.CurrentParliamentActorsAsync(actorSource, token)
                ?? throw new InvalidOperationException("Attendre la projection des acteurs et mandats avant les amendements.");
            var collectionVersion = GraphStore.AmendmentCollectionVersion(actorDocumentId);

            var stream = isAssembly ? connector.ReadAssembleeAsync(token) : connector.ReadSenatAsync(token);
            SourceDocument? document = null;
            var batch = new List<ParliamentaryAmendment>(250);
            var unchanged = false;
            var count = 0;
            var signatories = 0;
            await foreach (var amendment in stream.WithCancellation(token))
            {
                if (document is null)
                {
                    document = amendment.Document;
                    ParliamentarySnapshot.ValidateDates(document, lease);
                    unchanged = document.Id == lease.AcceptedDocumentId && collectionVersion == lease.AcceptedCollectionVersion;
                    if (!unchanged)
                    {
                        await graph.WriteDocumentAsync(source, runId, document, token);
                    }
                }

                if (document.Id != amendment.Document.Id)
                {
                    throw new InvalidDataException("Le flux d’amendements mélange plusieurs archives.");
                }

                count++;
                signatories += amendment.Signatories.Count;
                if (unchanged)
                {
                    continue;
                }
                batch.Add(amendment);
                if (batch.Count == 250)
                {
                    await graph.WriteAmendmentsAsync(source, actorSource, runId, document, actorDocumentId, batch, token);
                    batch.Clear();
                }
            }

            if (document is null || count == 0)
            {
                throw new InvalidDataException("Aucun amendement dans la période qualifiée.");
            }

            if (batch.Count > 0)
            {
                await graph.WriteAmendmentsAsync(source, actorSource, runId, document, actorDocumentId, batch, token);
            }

            await graph.AcceptAmendmentsAsync(source, actorSource, runId, document, actorDocumentId, unchanged,
                clock.GetUtcNow().ToString("O"), count, signatories, token);
            logger.LogInformation("Import {Source} {ImportId}. {Amendments} amendements et {Signatories} mentions nominatives reçues",
                source, runId, count, signatories);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
