using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record TimingEvidence(Guid Id, string Origin, string DocumentKey, string Version,
    string Sha256, string Url, string License, DateTime CollectedAt, DateTime ObservedAt, TimingSection[] Sections);

internal sealed record TimingSection(string Id, string RecordUrl, string Locator, string? Sha256,
    Guid? Reading, Guid? Verification, RawCitation[] Citations);

internal static class ActTimingRepository
{
    private sealed record EvidenceRow(long Observation, Guid Id, string Origin, string DocumentKey, string Version,
        string Sha256, string Url, string License, DateTime CollectedAt, DateTime ObservedAt, string Section,
        string? Locator, string? Digest, Guid? Reading, Guid? Verification, string? Citations);

    internal static async Task<List<DecisionItem>> AttachAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<DecisionItem> decisions, CancellationToken token)
    {
        var ids = decisions.Where(d => d is { EvidenceId: not null, DecisionKind: "nomination", EffectiveOn: null, SignedOn: not null })
            .Select(d => d.EvidenceId!.Value).Distinct().ToArray();
        if (ids.Length == 0)
            return decisions;

        var rows = await db.QueryAsync<EvidenceRow>(new CommandDefinition("""
            SELECT d.observation, t.id, t.origin, t.document_key AS DocumentKey, doc.version, doc.sha256, doc.url,
                   doc.license, doc.collected_at AS CollectedAt, t.observed_at AS ObservedAt,
                   p.section, r.locator, r.sha256 AS Digest, p.reading, p.verification, r.citations::text
            FROM unnest(@ids) d(observation)
            CROSS JOIN LATERAL ingestion.act_timing_evidence(d.observation) t
            JOIN ingestion.batch b ON b.id = t.batch_id
            JOIN ingestion.document doc ON doc.id = b.document_id
            CROSS JOIN LATERAL unnest(t.sections, t.readings, t.checks) WITH ORDINALITY p(section, reading, verification, ordinal)
            LEFT JOIN knowledge.available_timing_reading r ON r.binding_id = p.reading
            ORDER BY d.observation, p.ordinal
            """, new { ids }, tx, commandTimeout: 2, cancellationToken: token));
        var facts = rows.GroupBy(r => r.Observation).ToDictionary(group => group.Key, group =>
        {
            var head = group.First();
            var sections = group.Select(r => new TimingSection(r.Section, JorfConnector.ArticleUrl(r.Section),
                r.Locator ?? r.Section, r.Digest, r.Reading, r.Verification, r.Citations is null ? [] :
                    JsonSerializer.Deserialize<RawCitation[]>(r.Citations, JsonSerializerOptions.Web)!)).ToArray();
            return new TimingEvidence(head.Id, head.Origin, head.DocumentKey, head.Version, head.Sha256, head.Url,
                head.License, head.CollectedAt, head.ObservedAt, sections);
        });
        return decisions.Select(d => d.EvidenceId is { } id && facts.TryGetValue(id, out var proof) ?
            d with { TimingEvidence = proof } : d).ToList();
    }

    // All admissions for the same source already hold the publication lock.
    internal static async Task<long?> RecordAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid batch,
        JorfArticleScope article, string[] sections, Guid[] bindings, Func<string, DocumentTransfer?> permission, CancellationToken token)
    {
        var parameters = new
        {
            batch,
            article.TextId,
            article.ArticleId,
            day = article.PublishedOn.ToDateTime(TimeOnly.MinValue),
            sections,
            bindings
        };
        long? revision;
        SectionTiming[] available;
        using (var rows = await db.QueryMultipleAsync(new CommandDefinition("""
            INSERT INTO ingestion.nominal_text_scope AS existing (batch_id, text_id, published_on, act_articles)
            VALUES (@batch, @TextId, @day, @sections)
            ON CONFLICT (batch_id, text_id) DO UPDATE SET act_articles = EXCLUDED.act_articles
                WHERE existing.act_articles IS NULL;

            INSERT INTO ingestion.nominal_article_scope AS existing
                (batch_id, text_id, article_id, published_on, timing_reviews)
            SELECT @batch, @TextId, @ArticleId, @day, @bindings
            FROM ingestion.nominal_text_scope
            WHERE (batch_id, text_id, act_articles) = (@batch, @TextId, @sections)
            ON CONFLICT (batch_id, text_id, article_id) DO UPDATE
                SET timing_reviews = ARRAY(SELECT DISTINCT unnest(existing.timing_reviews || EXCLUDED.timing_reviews))
                WHERE NOT existing.timing_reviews @> EXCLUDED.timing_reviews;

            SELECT batch.revision FROM ingestion.batch batch
            JOIN ingestion.nominal_text_scope t ON t.batch_id = batch.id
            JOIN ingestion.nominal_article_scope a USING (batch_id, text_id)
            WHERE (t.batch_id, t.text_id, t.act_articles) = (@batch, @TextId, @sections)
              AND a.article_id = @ArticleId AND a.timing_reviews @> @bindings;

            SELECT r.section, r.input_document_id AS Document, r.binding_id AS Binding, r.attempt_id AS Attempt,
                   r.conversion_generation AS Generation, r.verdict,
                   capture.analysis_input ->> 'Authorization' AS Authorization, capture.analysis_input ->> 'Destination' AS Destination
            FROM ingestion.nominal_article_scope part
            JOIN knowledge.available_timing_reading r ON r.binding_id = ANY(part.timing_reviews)
              AND (r.batch_key, r.document_key, r.section) = (part.batch_id::text, part.text_id, part.article_id)
            JOIN ingestion.document capture ON capture.id = r.input_document_id
            WHERE (part.batch_id, part.text_id) = (@batch, @TextId)
            """, parameters, tx, cancellationToken: token)))
        {
            revision = await rows.ReadSingleOrDefaultAsync<long?>();
            available = (await rows.ReadAsync<SectionTiming>()).ToArray();
        }
        // A selected sibling can have been authorized under an earlier configuration.
        // Its receipt stays in the ledger, but cannot prove a new publication without that same grant.
        var grants = sections.Distinct().ToDictionary(id => id, permission);
        var approved = available.Where(r => grants.GetValueOrDefault(r.Section) is { MayPublish: true } grant &&
            (grant.Reference, grant.Destination) == (r.Authorization, r.Destination));
        if (revision is null || DocumentTiming.ConfirmAbsence(sections, approved) is not { } timing)
            return revision;
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.document_timing(batch_id, document_key, sections, readings, checks, origin)
            SELECT @batch, @TextId, @sections, @Readings, @Checks, 'corroborated'
            WHERE NOT EXISTS (
                SELECT FROM knowledge.document_timing
                WHERE (batch_id, document_key, sections, readings, checks) = (@batch, @TextId, @sections, @Readings, @Checks)
            )
            """, new { batch, article.TextId, sections, timing.Readings, timing.Checks }, tx, cancellationToken: token));
        return revision;
    }
}
