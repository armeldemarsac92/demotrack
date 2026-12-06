using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed class ParliamentVotesImport(
    GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<ParliamentVotesImport> logger)
{
    public Task<bool> RunAsync(string source, string actorSource, IAsyncEnumerable<ParliamentaryBallot> stream,
        CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            var actorDocumentId = await graph.CurrentParliamentActorsAsync(actorSource, token)
                ?? throw new InvalidOperationException("Attendre la projection des acteurs et mandats avant les votes.");

            SourceDocument? document = null;
            string? versionUpdatedAt = null;
            var positionsWithoutBallot = 0;
            var ballots = new List<ParliamentaryBallot>(12);
            long received = 0;
            long count = 0;
            var unchanged = false;
            await foreach (var ballot in stream.WithCancellation(token))
            {
                if (document is null)
                {
                    document = ballot.Document;
                    versionUpdatedAt = ballot.VersionUpdatedAt;
                    positionsWithoutBallot = ballot.PositionsWithoutBallot;
                    ParliamentarySnapshot.ValidateDates(document, lease, versionUpdatedAt);
                    unchanged = document.Id == lease.AcceptedDocumentId && actorDocumentId == lease.AcceptedCollectionVersion;
                    if (!unchanged)
                    {
                        await graph.WriteDocumentAsync(source, runId, document, token);
                    }
                }

                if (document.Id != ballot.Document.Id || versionUpdatedAt != ballot.VersionUpdatedAt ||
                    positionsWithoutBallot != ballot.PositionsWithoutBallot)
                {
                    throw new InvalidDataException("Le flux de scrutins mélange plusieurs archives.");
                }

                received += ballot.Votes.Count;
                count++;
                if (unchanged)
                {
                    continue;
                }

                ballots.Add(ballot);
                if (ballots.Count == 12)
                {
                    await graph.WriteVotesAsync(source, actorSource, runId, document, actorDocumentId, ballots, token);
                    ballots.Clear();
                }
            }

            if (document is null || count == 0)
            {
                throw new InvalidDataException("Aucun scrutin n’a été lu.");
            }

            if (ballots.Count > 0)
            {
                await graph.WriteVotesAsync(source, actorSource, runId, document, actorDocumentId, ballots, token);
            }

            var linked = await graph.CountVotesAsync(document.Id, actorDocumentId, token);
            if (linked < Math.Max(1, lease.Records * 0.8))
            {
                throw new InvalidDataException("La couverture des votes nominatifs est anormalement réduite. Importer d’abord les acteurs.");
            }

            await graph.AcceptVotesAsync(source, actorSource, runId, document, actorDocumentId, versionUpdatedAt, unchanged,
                clock.GetUtcNow().ToString("O"), count, received, linked, positionsWithoutBallot, token);
            logger.LogInformation(
                "Import {Source} {ImportId}. {Ballots} scrutins, {Votes} positions dont {Linked} reliées à un acteur, {WithoutBallot} positions sans scrutin",
                source, runId, count, received, linked, positionsWithoutBallot);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
