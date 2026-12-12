using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpMobilityOpinionEnrichment(NpgsqlDataSource dataSource, MobilityReadingPilotRun reader) : IEnrichmentProvider
{
    public string Kind => HatvpMobilityOpinionObservations.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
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

        return await reader.ObserveAsync(opinion, claim, entry.ObservationId, token);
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
