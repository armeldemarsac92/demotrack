using System.Globalization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class JorfAttributions
{
    internal const string Source = "jorf-attributions";

    internal static readonly JournalSource Journal = new(Source, """
        b.publication_mode = 'overlapping' AND b.rejected = 0
        AND b.coverage_start = DATE '1990-01-01' AND b.coverage_end = b.edition_order::date
        AND d.external_id = 'Freemium_jorf_global_' || to_char(b.edition_order, 'YYYYMMDD-HH24MISS') || '.tar.gz'
        AND d.url = @ExportBaseUrl || d.external_id AND d.published_on = b.coverage_end
        AND d.version = 'rules:1:stock:1990' || CASE WHEN extract(year FROM b.edition_order) = 1990 THEN ''
            ELSE to_char(b.edition_order, '-YYYY') END
        AND b.publication_scope = 'stock:' || d.external_id || ':' || d.sha256 || ':' || d.version
        AND EXISTS (SELECT FROM ingestion.source_scope s WHERE (s.source, s.scope, s.revision)
                    = (b.source, b.publication_scope, b.revision))
        AND EXISTS (SELECT FROM ingestion.batch_coverage c WHERE c.batch_id = b.id
                    AND c.kind = 'changed_document' AND c.observed = b.received)
        AND NOT ingestion.holder_archive_withdrawn(d.external_id, d.url, d.version, d.sha256)
        """, new { JorfConnector.ExportBaseUrl });

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, JorfSnapshot snapshot,
        CancellationToken token)
    {
        var document = snapshot.Document;
        if (snapshot.AttributionProofs is not { } proofs || snapshot.Acts.Count != 0 ||
            snapshot.Stock is not { } stock || snapshot.Texts <= 0 || snapshot.Articles <= 0 ||
            !JorfConnector.TryStockEditionOrder(document.ExternalId, out var edition) ||
            stock.Start != new DateOnly(1990, 1, 1) || stock.End != DateOnly.FromDateTime(edition) ||
            stock.Selector != (edition.Year == 1990 ? "stock:1990" : FormattableString.Invariant($"stock:1990-{edition.Year}")) ||
            document.Url != JorfConnector.ExportBaseUrl + document.ExternalId)
            throw new InvalidDataException("Les attestations exigent le stock JORF complet depuis 1990.");

        var archive = new ObservationDocument(document.ExternalId, $"rules:1:{stock.Selector}",
            document.Producer, document.Title, document.Url, document.License,
            DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture), stock.End, document.Sha256,
            snapshot.ProviderUpdatedAt)
        {
            WithdrawalAliases = [snapshot.ArchiveKey, $"{snapshot.ArchiveKey}:rules:1"]
        };

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, Source, token);
        var state = await db.QuerySingleAsync<(bool Older, bool Conflict, bool Withdrawn, Guid? Previous)>(
            new CommandDefinition("""
                WITH stocks AS (
                    SELECT b.*, d.external_id, d.url, d.sha256, d.version
                    FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.source IN ('jorf', 'jorf-attributions') AND split_part(d.version, ':', 3) = 'stock'
                      AND b.edition_order >= @edition
                )
                SELECT EXISTS (SELECT FROM stocks WHERE edition_order > @edition
                               AND coverage_start = DATE '1990-01-01' AND coverage_end = edition_order::date),
                       EXISTS (SELECT FROM stocks WHERE edition_order = @edition
                               AND (external_id, url, sha256) <> (@ExternalId, @Url, @Sha256)),
                       ingestion.holder_archive_withdrawn(@ExternalId, @Url, @Version, @Sha256),
                       (SELECT id FROM stocks WHERE source = @Source AND publication_scope = ''
                          AND edition_order = @edition AND version = @Version ORDER BY revision DESC LIMIT 1)
                """, new { edition, archive.ExternalId, archive.Url, archive.Sha256, archive.Version, Source },
                tx, cancellationToken: token));
        if (state.Withdrawn)
            return new(null, revision, "withdrawn", 0);
        if (state.Older)
            return new(null, revision, "superseded", 0);
        if (state.Conflict)
            throw new InvalidDataException("Le stock JORF a changé à date d’édition égale.");
        if (state.Previous is { } original)
            return new(original, revision, "unchanged", 0);

        var observations = proofs.Select(proof =>
        {
            if (!JorfConnector.HasValidAttributionIdentifiers(proof))
                throw new InvalidDataException("Identifiant JORF invalide dans une attestation de titulaire.");

            var evidence = new ObservationEvidence($"jorf:holder-attestation:{proof.TextId}:{proof.ArticleId}",
                proof.ArticleLocator, "official_record", proof.PublishedAt,
                [$"https://www.legifrance.gouv.fr/jorf/article_jo/{proof.ArticleId}",
                    $"https://www.legifrance.gouv.fr/jorf/id/{proof.TextId}", document.Url]);
            return new OfficialHolderAttestationObservation(evidence, JorfConnector.Source, proof.TextId, proof.ArticleId,
                proof.PersonName, proof.AuthorityRole, proof.SignedAt, proof.Title, proof.ArticleExcerpt,
                proof.SignatureExcerpt, proof.SignatureLocator, proof.StructureLocator,
                proof.SourceCitations.Select(citation =>
                    new OfficialDecisionCitation(citation.TextId, citation.SignedAt, citation.Locator)).ToArray(),
                AppointmentRoles: proof.AppointmentRoles);
        }).ToArray();

        // Even a stock without a witness has a receipt. It cannot revoke an earlier signature.
        var documents = proofs.Select(p => p.TextId).ToHashSet(StringComparer.Ordinal);
        var input = new ObservationSnapshot(Source, archive, observations, proofs.Count, 0, new Dictionary<string, int>())
        { Overlapping = true, ChangedDocuments = documents };
        var scope = $"stock:{archive.ExternalId}:{archive.Sha256}:{archive.Version}";
        var result = await SnapshotStore.AcceptAsync(db, tx, input, scope, null, token);
        if (result.Outcome == "accepted")
            await JorfStock.RecordEditionAsync(db, tx, result.BatchId, edition, stock, token);
        await tx.CommitAsync(token);
        return result;
    }
}
