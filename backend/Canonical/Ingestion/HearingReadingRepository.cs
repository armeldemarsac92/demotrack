using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record HearingReadingCapture(long DocumentId, string Sha256, string InputSha256, string Id, string GrantSha,
    string Authorization, string Destination, string? Annex, string Passages, string KnownBy,
    DateTime? PublishedOn, DateTime? ProviderUpdatedAt, string Title, string Producer, string License,
    string? Hearing, string? Page, string Locators, string Version, string Url, string Scope, string Cover,
    DateTime? DepositedOn, string CatalogueUrl)
{
    public override string ToString() => nameof(HearingReadingCapture);
}

internal static class HearingReadingRepository
{
    internal static Task<bool> WithdrawnAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source,
        string[] captureAliases, string[] rowAliases, CancellationToken token) =>
        db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source
                AND ((scope = 'document' AND external_id = ANY(@captureAliases)) OR
                     (scope = 'observation' AND external_id = ANY(@rowAliases))))
            """, new { source, captureAliases, rowAliases }, tx, cancellationToken: token));

    internal static async Task<(long DocumentId, bool Changed)?> StoreCatalogueAsync(NpgsqlConnection db,
        NpgsqlTransaction tx, string source, HearingAsset asset, string version, string[] aliases, string origin, CancellationToken token)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var document = asset.Document;
        var catalogueId = await StoreDocumentAsync(db, tx, source, document with { Version = version }, aliases, null, token);
        var current = await db.QuerySingleOrDefaultAsync<long?>(Command("""
            SELECT document_id FROM ingestion.hearing_report_capture WHERE source = @source AND report_key = @scope
            """, new { source, scope = asset.Scope }));
        var updated = await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.hearing_report_capture (source, report_key, document_id, deposited_on, cover_url, discovery, seen_at)
            VALUES (@source, @scope, @catalogueId, @deposited, @Cover, @origin, @collected)
            ON CONFLICT (source, report_key) DO UPDATE SET document_id = EXCLUDED.document_id,
                deposited_on = EXCLUDED.deposited_on, cover_url = EXCLUDED.cover_url,
                discovery = CASE WHEN ingestion.hearing_report_capture.document_id = EXCLUDED.document_id
                    THEN ingestion.hearing_report_capture.discovery ELSE EXCLUDED.discovery END,
                seen_at = greatest(ingestion.hearing_report_capture.seen_at, EXCLUDED.seen_at)
            WHERE ingestion.hearing_report_capture.seen_at <= EXCLUDED.seen_at
            """, new
        {
            source,
            scope = asset.Scope,
            catalogueId,
            deposited = asset.DepositedOn?.ToDateTime(TimeOnly.MinValue),
            asset.Cover,
            origin,
            collected = document.CollectedAt
        }));
        if (updated != 1)
            return null;

        return (catalogueId, current != catalogueId);
    }

    internal static async Task<DocumentApproval?> StoreReadingAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source,
        ObservationDocument captureDoc, string[] captureAliases, string input, CancellationToken token)
    {
        var documentId = await StoreDocumentAsync(db, tx, source, captureDoc, captureAliases, input, token);
        return await db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
            FROM ingestion.available_document_reading WHERE id = @documentId
            """, new { documentId }, tx, cancellationToken: token));
    }

    private static async Task<long> StoreDocumentAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source,
        ObservationDocument item, string[] withdrawalAliases, string? input, CancellationToken token)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var args = new
        {
            source,
            item.ExternalId,
            item.Version,
            item.Producer,
            item.Title,
            item.Url,
            item.License,
            item.CollectedAt,
            published = item.PublishedOn?.ToDateTime(TimeOnly.MinValue),
            item.Sha256,
            ProviderUpdatedAt = item.ProviderUpdatedAt?.ToUniversalTime(),
            withdrawalAliases,
            input
        };
        await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                collected_at, published_on, sha256, provider_updated_at, withdrawal_aliases, analysis_input)
            VALUES (@source, @ExternalId, @Version, @Producer, @Title, @Url, @License, @CollectedAt,
                @published, @Sha256, @ProviderUpdatedAt, @withdrawalAliases, @input::jsonb)
            ON CONFLICT (source, external_id, version, sha256) DO NOTHING
            """, args));
        return await db.ExecuteScalarAsync<long>(Command("""
            SELECT id FROM ingestion.document WHERE (source, external_id, version, sha256) = (@source, @ExternalId, @Version, @Sha256)
            """, args));
    }

    internal static Task<HearingReadingCapture?> FindReadingAsync(NpgsqlConnection db, string source, long id, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<HearingReadingCapture>(new CommandDefinition("""
            SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256",
                d.analysis_input->>'HearingGrantId' AS "Id", d.analysis_input->>'HearingGrantSha256' AS "GrantSha",
                d.analysis_input->>'Authorization' AS "Authorization", d.analysis_input->>'Destination' AS "Destination",
                (d.analysis_input->'HearingAnnex')::text AS "Annex", (d.analysis_input->'Passages')::text AS "Passages",
                least(original.published_on, (original.collected_at AT TIME ZONE 'Europe/Paris')::date)::text AS "KnownBy",
                original.published_on::timestamp AS "PublishedOn", original.provider_updated_at AS "ProviderUpdatedAt",
                original.title AS "Title", original.producer AS "Producer", original.license AS "License",
                (d.analysis_input->'Hearing')::text AS "Hearing", (d.analysis_input->'ReportPage')::text AS "Page",
                (d.analysis_input->'Locators')::text AS "Locators", original.version AS "Version", original.url AS "Url",
                c.report_key AS "Scope", c.cover_url AS "Cover", c.deposited_on::timestamp AS "DepositedOn", catalogue.url AS "CatalogueUrl"
            FROM ingestion.available_document_reading d
            JOIN ingestion.document original ON original.id = d.id
            JOIN ingestion.hearing_report_capture c ON c.document_id = (d.analysis_input->>'HearingCatalogueDocumentId')::bigint
            JOIN ingestion.document catalogue ON catalogue.id = c.document_id
            WHERE d.id = @id AND d.source = @source
            """, new { id, source }, cancellationToken: token));

    internal static Task RecheckReleaseAsync(NpgsqlConnection db, string source, string? id, string? hash, string? reference,
        string? destination, string? fields, string fingerprint, CancellationToken token)
    {
        return db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request q
            SET admission_fingerprint = @fingerprint,
                next_attempt_at = CASE WHEN q.outcome IN ('review-pending', 'unverified', 'admitted', 'no-anchored-fact')
                                       THEN statement_timestamp() ELSE q.next_attempt_at END,
                outcome = CASE WHEN q.outcome IN ('review-pending', 'unverified', 'admitted', 'no-anchored-fact')
                               THEN NULL ELSE q.outcome END
            FROM ingestion.available_document_reading d
            WHERE q.kind = 'document-admission' AND q.input_revision = d.id AND d.source = @source
              AND (q.admission_fingerprint IS DISTINCT FROM @fingerprint OR q.outcome = 'review-pending')
              AND (d.analysis_input ? 'HearingAnnex' OR d.analysis_input ? 'ReportPage'
                   OR (d.analysis_input ? 'Hearing' AND @fields = @dated))
              AND (d.analysis_input->>'HearingGrantId', d.analysis_input->>'HearingGrantSha256',
                   d.analysis_input->>'Authorization', d.analysis_input->>'Destination') = (@id, @hash, @reference, @destination)
            """, new
        {
            source,
            id,
            hash,
            reference,
            destination,
            dated = HearingRelease.DatedAffiliation,
            fields,
            fingerprint
        }, cancellationToken: token));
    }

    internal static Task<(Guid Attempt, string Facts, string Raw)> FindFactsAsync(NpgsqlConnection db, long documentId,
        string request, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
            SELECT n.attempt_id, n.facts::text, raw.anchored_facts::text
            FROM knowledge.document_normalized_facts n
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
            WHERE (n.document_id, n.request_key) = (@DocumentId, @request)
            """, new { DocumentId = documentId, request }, cancellationToken: token));

    internal static Task<IEnumerable<(string Scope, DateTime? Deposit, string Url, string Cover, string Discovery)>> RefreshCandidatesAsync(
        NpgsqlConnection db, string source, (string? Id, string? Hash, string? Reference, string? Destination)[] permitted, CancellationToken token)
    {
        return db.QueryAsync<(string Scope, DateTime? Deposit, string Url, string Cover, string Discovery)>(new CommandDefinition("""
            SELECT DISTINCT c.report_key, c.deposited_on::timestamp, d.url, c.cover_url, c.discovery
            FROM ingestion.hearing_report_capture c JOIN ingestion.document d ON d.id = c.document_id
            JOIN unnest(@ids, @hashes, @references, @destinations) authorized(id, sha, auth_ref, destination) ON d.sha256 = authorized.sha AND starts_with(authorized.id, d.url || '|')
            WHERE c.source = @source AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND NOT EXISTS (SELECT FROM ingestion.document reading
                  WHERE reading.source = c.source AND reading.analysis_input->>'HearingCatalogueDocumentId' = d.id::text
                    AND reading.analysis_input->>'HearingGrantId' = authorized.id
                    AND reading.analysis_input->>'Authorization' = authorized.auth_ref
                    AND reading.analysis_input->>'Destination' = authorized.destination)
            ORDER BY c.report_key LIMIT 5
            """, new
        {
            source,
            ids = permitted.Select(g => g.Id).ToArray(),
            hashes = permitted.Select(g => g.Hash).ToArray(),
            references = permitted.Select(g => g.Reference).ToArray(),
            destinations = permitted.Select(g => g.Destination).ToArray()
        },
            cancellationToken: token));
    }
}
