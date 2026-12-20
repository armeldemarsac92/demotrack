using System.Globalization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class EthicsObservations(EthicsConnector connector, NpgsqlDataSource dataSource)
{
    internal const string MappingVersion = "rules:4";

    internal static ActIdentifier Opinion(string number, DateOnly day) =>
        new("hatvp-mobility-opinion", number.ToUpperInvariant().Replace("-A-", "-", StringComparison.Ordinal), day);

    public async Task<SnapshotResult> ImportAsync(CancellationToken token) =>
        await AcceptAsync(await connector.ReadAsync(token), token);

    internal async Task<SnapshotResult> AcceptAsync(IReadOnlyList<EthicsOpinion> opinions, CancellationToken token)
    {
        if (opinions.Count == 0 || opinions.Any(o => o.Document != opinions[0].Document))
            throw new InvalidDataException("Le lot doit correspondre à un unique catalogue des avis.");
        var catalogue = opinions[0].Document;
        var acquired = DateTimeOffset.Parse(catalogue.CollectedAt, CultureInfo.InvariantCulture);
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, EthicsConnector.Source, token);
        var current = await db.QuerySingleOrDefaultAsync<Edition>(new CommandDefinition("""
            SELECT b.id AS "BatchId", b.revision, d.sha256 AS "Sha256",
                   greatest(d.collected_at, b.last_confirmed_at) AS "Confirmed"
            FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
            WHERE b.source = @source AND b.publication_scope = ''
            ORDER BY b.revision DESC LIMIT 1
            """, new { source = EthicsConnector.Source }, tx, cancellationToken: token));
        if (current is not null && acquired.UtcDateTime <= current.Confirmed && catalogue.Sha256 != current.Sha256)
            return new SnapshotResult(current.BatchId, current.Revision, "preserved-current-edition", 0);

        var document = new ObservationDocument("ethics:catalogue", MappingVersion, catalogue.Producer,
            catalogue.Title, catalogue.Url, catalogue.License, acquired, null, catalogue.Sha256)
        {
            PublicKey = catalogue.Id,
            WithdrawalAliases = [catalogue.ExternalId]
        };
        var observations = opinions.Select(opinion =>
        {
            var date = DateOnly.ParseExact(opinion.OpinionDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var evidence = new ObservationEvidence(opinion.Id, opinion.Locator, "official_record", date,
                [opinion.ReferenceUrl], DocumentAliases: [opinion.ReferenceUrl, catalogue.Id, catalogue.Sha256, catalogue.Url]);
            return new EthicsOpinionObservation(evidence, opinion.Number, date, opinion.Category, opinion.Outcome,
                opinion.ReferenceUrl, opinion.NominalSubjectName is { } name ? ObservationNames.Normalize(name) : null,
                opinion.PublicationFormat)
            {
                Registration = EthicsConnector.MobilityCategories.Contains(opinion.Category)
                    ? new ActRegistration(Opinion(opinion.Number, date), opinion.ReferenceUrl) : null
            };
        }).ToArray();
        var snapshot = new ObservationSnapshot(EthicsConnector.Source, document, observations, opinions.Count, 0,
            new Dictionary<string, int> { ["ethics_opinion"] = 1 });
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, "", current?.Revision, token);
        if (result.Outcome is not ("accepted" or "unchanged"))
            return result;

        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.batch SET last_confirmed_at = @acquired
            WHERE id = @BatchId AND (last_confirmed_at IS NULL OR last_confirmed_at < @acquired);
            INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
            SELECT @kind, o.external_id, @Revision, 0
            FROM ingestion.ethics_opinion_observation e
            JOIN ingestion.observation o ON o.id = e.observation_id
            WHERE e.batch_id = @BatchId AND e.category = ANY(@categories)
            ON CONFLICT DO NOTHING
            """, new
        {
            result.BatchId,
            result.Revision,
            acquired,
            kind = HatvpMobilityOpinionEnrichment.Kind,
            categories = EthicsConnector.MobilityCategories
        }, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return result;
    }

    private sealed record Edition(Guid BatchId, long Revision, string Sha256, DateTime Confirmed);
}
