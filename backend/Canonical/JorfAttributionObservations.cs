using System.Globalization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class JorfAttributionObservations
{
    public const string Source = "jorf-attributions";

    internal static async Task<SnapshotResult> CollectAsync(JorfConnector jorf, SnapshotStore snapshots,
        CancellationToken token, CollectionLease? lease = null)
    {
        var archive = await jorf.ReadFullStockAsync(token, captureAttributionProofs: true);
        return await snapshots.AcceptAsync(BuildSnapshot(archive), token, lease);
    }

    internal static ObservationSnapshot BuildSnapshot(JorfSnapshot snapshot)
    {
        var document = snapshot.Document;
        var edition = snapshot.EditionOrder;
        var lastDay = DateOnly.FromDateTime(edition);
        if (snapshot.AttributionProofs is not { } proofs || snapshot.Stock is not { } stock ||
            stock.Start != new DateOnly(1990, 1, 1) || stock.End != lastDay ||
            snapshot.StockArticleBaseId is not null || snapshot.Texts <= 0 || snapshot.Articles <= 0 ||
            !JorfConnector.TryStockEditionOrder(document.ExternalId, out var filenameEdition) || edition != filenameEdition ||
            document.Url != JorfConnector.ExportBaseUrl + document.ExternalId)
        {
            throw new InvalidDataException("La collecte des attestations d’attributions nécessite une archive complète du stock JORF.");
        }

        var collectedAt = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var archive = new ObservationDocument(document.ExternalId, $"rules:1:{stock.Selector}",
            document.Producer, document.Title, document.Url, document.License, collectedAt,
            lastDay, document.Sha256, snapshot.ProviderUpdatedAt);
        var observations = proofs.Select(proof =>
        {
            var key = $"jorf:holder-attestation:{proof.TextId}:{proof.ArticleId}";
            var evidence = new ObservationEvidence(key, proof.ArticleLocator, "official_record", proof.PublishedAt,
                [$"https://www.legifrance.gouv.fr/jorf/article_jo/{proof.ArticleId}",
                    $"https://www.legifrance.gouv.fr/jorf/id/{proof.TextId}", document.Url],
                WithdrawalKeys: [new("document", proof.TextId), new("document", proof.ArticleId)]);
            return new OfficialHolderAttestationObservation(evidence, proof.TextId, proof.ArticleId,
                proof.PersonName, proof.AuthorityRole, proof.SignedAt, proof.ArticleExcerpt, proof.SignatureExcerpt,
                proof.SignatureLocator, proof.StructureLocator, proof.SourceCitations);
        }).ToArray();

        return new ObservationSnapshot(Source, archive, observations, Received: proofs.Length, Rejected: 0,
            MinimumCoverage: new Dictionary<string, int>(), CoverageStart: stock.Start, CoverageEnd: stock.End,
            EditionOrder: edition, DocumentWithdrawalAliases: [document.Url]);
    }
}
