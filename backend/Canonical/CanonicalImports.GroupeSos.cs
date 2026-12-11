using System.Net;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalImports
{
    private async Task<SnapshotResult> ImportGroupeSosNewsAsync(string selector, CancellationToken token, CollectionLease? lease)
    {
        var today = AssembleeHearingConnector.CivilDate(clock.GetUtcNow());
        var (from, through) = ParsePublicationDateWindow(selector) ?? (today.AddDays(-PublicationDateWindowDays + 1), today);
        if (through > today)
            throw new ArgumentOutOfRangeException(nameof(selector), "La fenêtre de collecte se termine dans le futur.");

        var entries = await groupeSos.ReadCatalogueAsync(from, through, token);
        var summary = new SnapshotResult(null, 0, "no-result", 0);
        var accepted = false;
        var failed = false;
        foreach (var entry in entries)
        {
            SnapshotResult result;
            try
            {
                var article = await groupeSos.ReadArticleAsync(entry, token);
                result = await store.AcceptAsync(GroupeSosNewsObservations.BuildSnapshot(article), token, lease);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidDataException or IOException or OperationCanceledException
                    or HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests })
            {
                failed = true;
                logger.LogWarning("Actualité du Groupe SOS {Article} non importée. {Reason}", entry.ArticleUrl.AbsolutePath, error.Message);
                continue;
            }

            logger.LogInformation("Actualité du Groupe SOS {Article} {Outcome}, révision {Revision}. {Count} observations.",
                entry.ArticleUrl.AbsolutePath, result.Outcome, result.Revision, result.Observations);
            accepted |= result.Outcome == "accepted";
            if (result.BatchId is not null && result.Revision >= summary.Revision)
                summary = summary with { BatchId = result.BatchId, Revision = result.Revision };
            if (summary.Outcome != "unchanged")
                summary = summary with { Outcome = result.Outcome };
            summary = summary with { Observations = summary.Observations + result.Observations };
        }

        return failed ? summary with { Outcome = "partial" }
            : accepted ? summary with { Outcome = "accepted" } : summary;
    }
}
