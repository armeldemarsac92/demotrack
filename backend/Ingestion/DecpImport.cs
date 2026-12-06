using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class DecpImport(
    DecpConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<DecpImport> logger)
{
    private const string Source = DecpConnector.Source;
    private const int BatchSize = 250;

    public Task<bool> RunAsync(string period, CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, _, token) =>
        {
            var annual = period is { Length: 4 };
            SourceDocument? document = null;
            DecpPublication? prior = null;
            var batch = new List<DecpRecord>(BatchSize);
            var unchanged = false;
            var catalogUnchanged = false;
            var writeRows = false;
            string? verifiedCatalogSha1 = null;
            long accepted = 0;
            await foreach (var record in connector.ReadAsync(period, token, CheckArchiveAsync))
            {
                if (document is null)
                {
                    document = record.Document;
                    if (!annual)
                    {
                        prior = await graph.GetLatestDecpPublicationAsync(document.Filename, token);
                    }

                    unchanged = prior?.Id == document.Id && prior.IdentifiersValidated;
                    // Replay legacy annual rows when a previously accepted archive has no integrity receipt.
                    writeRows = !unchanged || (annual && prior?.CatalogSha1 is null);
                    if (writeRows)
                    {
                        if (prior is not null && prior.Id != document.Id)
                        {
                            EnsurePublicationDate(prior.PublishedAt, document.PublishedAt);
                        }

                        await graph.WriteDecpDocumentAsync(runId, document, token);
                    }
                }

                accepted++;
                if (writeRows)
                {
                    batch.Add(record);
                    if (batch.Count == BatchSize)
                    {
                        await graph.WriteDecpAsync(runId, document.Id, batch, token);
                        batch.Clear();
                    }
                }
            }

            if (document is null && !catalogUnchanged)
            {
                throw new InvalidDataException("Aucun marché DECP muni d’un identifiant acheteur exploitable.");
            }

            var documentId = document?.Id ?? prior!.Id;
            if (batch.Count > 0)
            {
                await graph.WriteDecpAsync(runId, documentId, batch, token);
            }

            DecpCounts counts;
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                counts = await graph.CountDecpAsync(documentId, token);
                if ((!catalogUnchanged && counts.Occurrences != accepted) || counts.Versions == 0)
                {
                    throw new InvalidDataException("Les occurrences DECP lues et leurs preuves stockées diffèrent.");
                }

                if (prior is not null && prior.Id != documentId)
                {
                    var missing = await graph.CountMissingDecpContractsAsync(prior.Id, documentId, token);
                    if (missing > 0)
                    {
                        throw new InvalidDataException(
                            $"La ressource DECP de {period} omet {missing} marchés de la version déjà validée.");
                    }
                }
            }

            unchanged |= catalogUnchanged;
            await graph.AcceptDecpSnapshotAsync(runId, document, prior, unchanged, verifiedCatalogSha1,
                clock.GetUtcNow().ToString("O"), counts, token);
            logger.LogInformation("Import {Source} {ImportId}. {Period}, {Contracts} marchés, {Versions} versions, {Duplicates} doublons exacts",
                Source, runId, period, counts.Contracts, counts.Versions, counts.Occurrences - counts.Versions);
            return unchanged;

            async Task<bool> CheckArchiveAsync(DecpConnector.Resource resource, CancellationToken checkToken)
            {
                prior = await graph.GetLatestDecpPublicationAsync(resource.Filename, checkToken);
                verifiedCatalogSha1 = resource.CatalogSha1;
                catalogUnchanged = prior is { IdentifiersValidated: true, CatalogSha1: not null } &&
                    prior.ResourceId == resource.Id.ToString("D") &&
                    string.Equals(prior.CatalogSha1, resource.CatalogSha1, StringComparison.OrdinalIgnoreCase);
                return catalogUnchanged;
            }
        }, cancellationToken, changedOutcome: "accepted");

    private static void EnsurePublicationDate(string? priorDate, string? candidateDate)
    {
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal;
        if (DateTimeOffset.TryParse(priorDate, CultureInfo.InvariantCulture, styles, out var prior) &&
            (!DateTimeOffset.TryParse(candidateDate, CultureInfo.InvariantCulture, styles, out var candidate) ||
                candidate < prior))
        {
            throw new InvalidDataException("La ressource DECP remplaçante est plus ancienne ou n’est pas datée.");
        }
    }
}
