using System.Globalization;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class DecpImport(
    DecpConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<DecpImport> logger)
{
    private const string Source = DecpConnector.Source;
    private const int BatchSize = 250;

    public Task<bool> RunAsync(string month, CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, _, token) =>
        {
            SourceDocument? document = null;
            DecpPublication? prior = null;
            var batch = new List<DecpRecord>(BatchSize);
            var unchanged = false;
            long accepted = 0;
            await foreach (var record in connector.ReadAsync(month, token))
            {
                if (document is null)
                {
                    document = record.Document;
                    prior = await graph.GetCurrentDecpPublicationAsync(document.Filename, token);
                    unchanged = prior?.Id == document.Id && prior.IdentifiersValidated;
                    if (!unchanged)
                    {
                        if (prior is not null && prior.Id != document.Id)
                        {
                            EnsurePublicationDate(prior.PublishedAt, document.PublishedAt);
                        }

                        await graph.WriteDecpDocumentAsync(runId, document, token);
                    }
                }

                accepted++;
                if (!unchanged)
                {
                    batch.Add(record);
                    if (batch.Count == BatchSize)
                    {
                        await graph.WriteDecpAsync(runId, document.Id, batch, token);
                        batch.Clear();
                    }
                }
            }

            if (document is null)
            {
                throw new InvalidDataException("Aucun marché DECP muni d’un identifiant acheteur exploitable.");
            }

            if (batch.Count > 0)
            {
                await graph.WriteDecpAsync(runId, document.Id, batch, token);
            }

            DecpCounts counts;
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                counts = await graph.CountDecpAsync(document.Id, token);
                if (counts.Occurrences != accepted || counts.Versions == 0)
                {
                    throw new InvalidDataException("Les occurrences DECP lues et leurs preuves stockées diffèrent.");
                }

                if (prior is not null && prior.Id != document.Id)
                {
                    var missing = await graph.CountMissingDecpContractsAsync(prior.Id, document.Id, token);
                    if (missing > 0)
                    {
                        throw new InvalidDataException(
                            $"La ressource DECP de {month} omet {missing} marchés de la version déjà publiée.");
                    }
                }
            }

            var publishedAt = prior?.Id == document.Id ? prior.PublishedAt : document.PublishedAt;
            await graph.CompleteDecpAsync(runId, document.Id, publishedAt, unchanged,
                clock.GetUtcNow().ToString("O"), counts, token);
            logger.LogInformation("Import {Source} {ImportId}. {Month}, {Contracts} marchés, {Versions} versions, {Duplicates} doublons exacts",
                Source, runId, month, counts.Contracts, counts.Versions, counts.Occurrences - counts.Versions);
            return unchanged;
        }, cancellationToken);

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
