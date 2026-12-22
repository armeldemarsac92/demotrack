using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class FilingNoticeRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Claim(long Id, string Source, string RecordKey, Guid? BatchId, byte[]? Fingerprint,
        bool Latest, bool Disputed, bool Revoked, bool DocumentAvailable, bool EvidenceAvailable);

    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    // All participating adapters take this lock before changing competing
    // editions. A source lock alone cannot serialize different adapters.
    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<IEnumerable<Claim>> ClaimsAsync(string? source, string? key) =>
        db.QueryAsync<Claim>(Command("""
            WITH RECURSIVE affected(source, record_key) AS (
                SELECT source, record_key FROM ingestion.filing_edition
                WHERE (@source::text IS NULL OR source = @source)
                  AND (@key::text IS NULL OR record_key = @key)
                UNION
                SELECT peer.source, peer.record_key
                FROM affected
                JOIN ingestion.filing_edition member USING (source, record_key)
                JOIN ingestion.filing_edition peer ON peer.notice_fingerprint = member.notice_fingerprint
            )
            SELECT f.id, f.source, f.record_key AS "RecordKey", f.batch_id AS "BatchId",
                   f.notice_fingerprint AS "Fingerprint", f.active OR f.notice_disputed AS "Latest",
                   f.notice_disputed AS "Disputed", f.revoked,
                   f.document_id IS NOT NULL AND NOT EXISTS (
                       SELECT FROM ingestion.withdrawn_document w WHERE w.id = f.document_id
                   ) AS "DocumentAvailable",
                   EXISTS (
                       SELECT FROM ingestion.batch b
                       JOIN ingestion.public_observation proof ON proof.batch_id = b.id AND proof.kind = 'organization'
                       LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
                       WHERE b.id = f.batch_id AND coalesce(linked.document_id, b.document_id) = f.document_id
                   ) AS "EvidenceAvailable"
            FROM affected JOIN ingestion.filing_edition f USING (source, record_key)
            """, new { source, key }));

    internal Task<bool> HasFilingsAsync(string source) =>
        db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.filing_edition WHERE source = @source)
            """, new { source }));

    internal Task SetDisputedAsync(long[] ids, bool disputed) =>
        db.ExecuteAsync(Command("""
            WITH changed AS (
                UPDATE ingestion.filing_edition
                SET active = @active, notice_disputed = @disputed
                WHERE id = ANY(@ids) AND notice_disputed <> @disputed
                RETURNING id
            )
            INSERT INTO knowledge.filing_notice_transition (edition_id, disputed)
            SELECT id, @disputed FROM changed
            """, new { ids, disputed, active = !disputed }));

    // Older selection receipts held multiple documents. Each observation
    // can name only the notice of its own effective document.
    internal Task<IEnumerable<(long Id, string[] References)>> LegacyReferencesAsync() =>
        db.QueryAsync<(long, string[])>(Command("""
            SELECT f.id, proof.document_references AS "References"
            FROM ingestion.filing_edition f
            JOIN ingestion.batch b ON b.id = f.batch_id
            JOIN ingestion.observation proof ON proof.batch_id = b.id AND proof.kind = 'organization'
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
            WHERE f.notice_fingerprint IS NULL AND f.document_id = coalesce(linked.document_id, b.document_id)
            """));

    internal Task RestoreAsync(long id, byte[] fingerprint) => db.ExecuteAsync(Command("""
        UPDATE ingestion.filing_edition SET notice_fingerprint = @fingerprint
        WHERE id = @id AND notice_fingerprint IS NULL
        """, new { id, fingerprint }));
}
