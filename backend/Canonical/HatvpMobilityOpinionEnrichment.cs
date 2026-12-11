using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpMobilityOpinionEnrichment(NpgsqlDataSource dataSource,
    HatvpMobilityOpinionObservations opinions, SnapshotStore snapshots, MobilityReadingPilotRun pilot) : IEnrichmentProvider
{
    public string Kind => HatvpMobilityOpinionObservations.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var usePilot = pilot.Matches(claim.RequestKey);
        if (claim.ResumeResponse && !usePilot)
            return new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged);

        var entry = await ReadCatalogueEntryAsync(claim.RequestKey, token);
        if (entry is null)
            return new EnrichmentResult("catalogue-entry-unavailable", claim.ResumeResponse ? null : TimeSpan.FromDays(7));

        var evidence = new ObservationEvidence(entry.ExternalId, entry.Locator, "official_record", entry.OpinionOn,
            [entry.ReferenceUrl], Document: new ObservationDocument(entry.DocumentKey, entry.Version, entry.Producer,
                entry.Title, entry.Url, entry.License, new DateTimeOffset(entry.CollectedAt), entry.PublishedOn, entry.Sha256));
        var opinion = new EthicsOpinionObservation(evidence, entry.Number, entry.OpinionOn,
            entry.Category, entry.Outcome, entry.ReferenceUrl, NormalizedSubjectName: entry.NormalizedSubjectName);
        if (!HatvpMobilityOpinionObservations.IsCandidate(opinion))
            return new EnrichmentResult("unsupported");

        if (usePilot)
            return await pilot.ObserveAsync(opinion, claim, entry.ObservationId, token);

        var snapshot = await opinions.ReadAsync(opinion, token);
        var stored = await snapshots.AcceptEvidenceAsync(snapshot, claim, entry.ObservationId, entry.OpinionOn, token);
        if (stored.Outcome == "superseded")
            return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));
        if (stored.Outcome is not ("accepted" or "unchanged"))
            return new EnrichmentResult(stored.Outcome);

        return snapshot.Observations.Count > 0
            ? new EnrichmentResult("documented", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }

    private async Task<CatalogueEntry?> ReadCatalogueEntryAsync(string key, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<CatalogueEntry>(new CommandDefinition("""
            SELECT proof.id AS ObservationId, proof.external_id AS ExternalId, proof.locator,
                   opinion.opinion_number AS Number, opinion.opinion_on AS OpinionOn, opinion.category, opinion.outcome, opinion.normalized_subject_name AS NormalizedSubjectName,
                   opinion.reference_url AS ReferenceUrl, document.external_id AS DocumentKey, document.version,
                   document.producer, document.title, document.url, document.license, document.collected_at AS CollectedAt,
                   document.published_on AS PublishedOn, document.sha256
            FROM ingestion.source AS source
            JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
                (source.key, source.revision)
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projected.source, projected.revision)
            JOIN ingestion.observation AS entry ON (entry.batch_id, entry.external_id) = (batch.id, @key)
            JOIN ingestion.public_observation AS proof ON proof.id = entry.id
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE source.key = 'ethics'
            """, new { key }, cancellationToken: token));
    }

    private sealed record CatalogueEntry(long ObservationId, string ExternalId, string Locator, string Number,
        DateOnly OpinionOn, string Category, string? Outcome, string? NormalizedSubjectName, string ReferenceUrl, string DocumentKey, string Version,
        string Producer, string Title, string Url, string License, DateTime CollectedAt, DateOnly? PublishedOn, string Sha256);
}
