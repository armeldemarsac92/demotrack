using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class FilingRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Edition(string RecordKey, long NativeRevision, string? Sha256, Guid? BatchId, long? Revision);

    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<Dictionary<string, Edition>> CurrentAsync(string source, string[] keys) =>
        (await db.QueryAsync<Edition>(Command("""
            SELECT f.record_key AS "RecordKey", f.native_revision AS "NativeRevision", d.sha256,
                   f.batch_id AS "BatchId", b.revision
            FROM ingestion.filing_edition f
            LEFT JOIN ingestion.document d ON d.id = f.document_id
            LEFT JOIN ingestion.batch b ON b.id = f.batch_id
            WHERE f.source = @source AND f.record_key = ANY(@keys) AND f.active
            """, new { source, keys }))).ToDictionary(f => f.RecordKey, StringComparer.Ordinal);

    internal Task ConfirmAsync(string source, string key, DateTimeOffset collectedAt) =>
        db.ExecuteAsync(Command("""
            UPDATE ingestion.filing_edition SET confirmed_at = @collectedAt
            WHERE source = @source AND record_key = @key AND active AND confirmed_at < @collectedAt
            """, new { source, key, collectedAt = collectedAt.ToUniversalTime() }));

    internal Task RecordAsync(string source, OrganizationFiling item, Guid? batchId) =>
        db.ExecuteAsync(Command("""
            UPDATE ingestion.filing_edition SET active = false
            WHERE source = @source AND record_key = @key AND active;
            INSERT INTO ingestion.filing_edition
                (source, record_key, native_revision, document_id, batch_id, active, revoked, confirmed_at)
            VALUES (@source, @key, @Revision, (SELECT document_id FROM ingestion.batch WHERE id = @batchId),
                    @batchId, true, @Revoked, @collectedAt)
            """, new
        {
            source,
            key = item.Document.ExternalId,
            item.Revision,
            batchId,
            item.Revoked,
            collectedAt = item.Document.CollectedAt.ToUniversalTime()
        }));
}
