using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class FilingRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Edition(string RecordKey, long NativeRevision, string? Sha256, Guid? BatchId, long? Revision);

    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<Edition?> CurrentAsync(string source, string key) =>
        await db.QuerySingleOrDefaultAsync<Edition>(Command("""
            SELECT f.record_key AS "RecordKey", f.native_revision AS "NativeRevision", d.sha256,
                   f.batch_id AS "BatchId", b.revision
            FROM ingestion.filing_edition f
            LEFT JOIN ingestion.document d ON d.id = f.document_id
            LEFT JOIN ingestion.batch b ON b.id = f.batch_id
            WHERE f.source = @source AND f.record_key = @key AND f.active
            """, new { source, key }));

    // The source lock covers other admissions, including independent
    // selections. A withheld edition may have only a notice fingerprint.
    internal async Task EnsureUniqueNoticeAsync(string source, string key, string notice)
    {
        var fingerprint = NoticeFingerprint(notice);
        var owner = await db.QueryFirstOrDefaultAsync<string>(Command("""
            SELECT record_key FROM ingestion.filing_edition
            WHERE source = @source AND notice_fingerprint = @fingerprint AND record_key <> @key
            LIMIT 1
            """, new { source, key, fingerprint }));
        if (owner is not null || await HasHistoricalNoticeAsync(source, key, notice))
            throw new InvalidDataException("Plusieurs dépôts citent le même avis de publication.");
    }

    private async Task<bool> HasHistoricalNoticeAsync(string source, string key, string notice)
    {
        // For older receipts, select only the observation of this document,
        // even in batches that contained several independent filings.
        var references = await db.QueryAsync<string>(Command("""
            SELECT unnest(proof.document_references)
            FROM ingestion.filing_edition f
            JOIN ingestion.batch b ON b.id = f.batch_id
            JOIN ingestion.observation proof ON proof.batch_id = b.id AND proof.kind = 'organization'
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
            WHERE f.source = @source AND f.record_key <> @key AND f.notice_fingerprint IS NULL
              AND f.document_id = coalesce(linked.document_id, b.document_id)
            """, new { source, key }));
        return references.Contains(notice, StringComparer.OrdinalIgnoreCase);
    }

    private static byte[]? NoticeFingerprint(string? notice) => notice is null ? null :
        SHA256.HashData(Encoding.UTF8.GetBytes(notice.ToUpperInvariant()));

    internal Task CompleteAsync(string source, string key) =>
        db.ExecuteAsync(Command("""
            DELETE FROM ingestion.pending_filing WHERE source = @source AND record_key = @key
            """, new { source, key }));

    internal async Task ConfirmAsync(string source, OrganizationFiling item)
    {
        var key = item.Document.ExternalId;
        await db.ExecuteAsync(Command("""
            UPDATE ingestion.filing_edition SET confirmed_at = @collectedAt
            WHERE source = @source AND record_key = @key AND active AND confirmed_at < @collectedAt
            """, new { source, key, collectedAt = item.Document.CollectedAt.ToUniversalTime() }));

        await RecoverClosureAsync(source, item);
    }

    internal async Task RecoverClosureAsync(string source, OrganizationFiling item)
    {
        var key = item.Document.ExternalId;
        // Older receipts did not retain the closure. Only an identical, still
        // admissible native document may complete its own retained edition.
        if (item.Revoked || item.Closure is not { } closure)
            return;

        await db.ExecuteAsync(Command("""
            UPDATE ingestion.filing_edition f
            SET closing_date = CAST(@date AS date), closing_precision = @Precision,
                closing_raw = @Raw, closing_locator = @Locator, deposit_type = @DepositType
            FROM ingestion.document d
            WHERE f.source = @source AND f.record_key = @key AND f.native_revision = @Revision
              AND NOT f.revoked AND f.closing_date IS NULL
              AND d.id = f.document_id AND d.sha256 = @Sha256
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND EXISTS (
                  SELECT FROM ingestion.public_observation proof
                  LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
                  JOIN ingestion.batch b ON b.id = proof.batch_id
                  WHERE proof.batch_id = f.batch_id AND proof.kind = 'organization'
                    AND proof.external_id = @observationKey
                    AND coalesce(linked.document_id, b.document_id) = f.document_id
              )
            """, new
        {
            source,
            key,
            item.Revision,
            item.Document.Sha256,
            observationKey = item.Observation.Evidence.ExternalId,
            date = closure.Date.ToDateTime(TimeOnly.MinValue),
            closure.Precision,
            closure.Raw,
            closure.Locator,
            item.DepositType
        }));
    }

    internal Task RecordAsync(string source, OrganizationFiling item, Guid? batchId)
    {
        var retained = batchId is not null && !item.Revoked;
        var closure = retained ? item.Closure : null;
        return db.ExecuteAsync(Command("""
            UPDATE ingestion.filing_edition SET active = false
            WHERE source = @source AND record_key = @key AND active;
            INSERT INTO ingestion.filing_edition
                (source, record_key, native_revision, document_id, batch_id, active, revoked, confirmed_at,
                 closing_date, closing_precision, closing_raw, closing_locator, deposit_type, notice_fingerprint)
            VALUES (@source, @key, @Revision, (SELECT document_id FROM ingestion.batch WHERE id = @batchId),
                    @batchId, true, @Revoked, @collectedAt, CAST(@date AS date), @precision, @raw, @locator, @depositType, @fingerprint)
            """, new
        {
            source,
            key = item.Document.ExternalId,
            item.Revision,
            batchId,
            item.Revoked,
            collectedAt = item.Document.CollectedAt.ToUniversalTime(),
            date = closure?.Date.ToDateTime(TimeOnly.MinValue),
            precision = closure?.Precision,
            raw = closure?.Raw,
            locator = closure?.Locator,
            depositType = retained ? item.DepositType : null,
            fingerprint = NoticeFingerprint(item.UniqueNotice)
        }));
    }
}
