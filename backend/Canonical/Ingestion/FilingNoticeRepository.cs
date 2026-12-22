using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class FilingNoticeRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Claim(long Id, string Source, string RecordKey, long Revision, Guid? BatchId, byte[]? Fingerprint,
        bool Active, bool Disputed, bool Copy, bool Revoked, bool DocumentAvailable, bool EvidenceAvailable,
        bool Projected, bool Original)
    {
        internal FilingAssertion? Assertion { get; init; }
        internal bool Latest => Active || Disputed || Copy;
        internal bool Available => DocumentAvailable && EvidenceAvailable && !Revoked;
        internal string? Notice => Fingerprint is null ? null : Convert.ToHexString(Fingerprint);
    }

    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    // All participating adapters take this lock before changing competing
    // editions. A source lock alone cannot serialize different adapters.
    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<IEnumerable<Claim>> ClaimsAsync(string? source, string? key) =>
        db.QueryAsync<Claim, FilingAssertion, Claim>(Command("""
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
            SELECT f.id, f.source, f.record_key AS "RecordKey", f.native_revision AS "Revision", f.batch_id AS "BatchId",
                   f.notice_fingerprint AS "Fingerprint", f.active,
                   f.notice_disputed AS "Disputed", f.notice_copy AS "Copy", f.revoked,
                   f.document_id IS NOT NULL AND NOT EXISTS (
                       SELECT FROM ingestion.withdrawn_document w WHERE w.id = f.document_id
                   ) AS "DocumentAvailable",
                   EXISTS (SELECT FROM ingestion.public_observation WHERE id = proof.id) AS "EvidenceAvailable",
                   projected.revision IS NOT NULL AS "Projected", coalesce(origin.is_original, false) AS "Original",
                   origin.original_authority AS "Authority", origin.original_reference AS "Reference",
                   f.record_key AS "NativeKey", f.native_revision AS "Revision", proof.source_record_id AS "Edition",
                   claim.siren, proof.normalized_name AS "Name", doc.sha256, doc.published_on::timestamp AS "Publication",
                   f.closing_date::timestamp AS "ClosingDate", f.closing_precision AS "Precision", f.deposit_type AS "DepositType"
            FROM affected JOIN ingestion.filing_edition f USING (source, record_key)
            LEFT JOIN ingestion.batch b ON b.id = f.batch_id
            LEFT JOIN knowledge.scope_projection projected ON (projected.source, projected.scope, projected.revision) =
                (b.source, b.publication_scope, b.revision)
            LEFT JOIN ingestion.document doc ON doc.id = f.document_id
            LEFT JOIN LATERAL (
                SELECT o.id, o.source_record_id, org.normalized_name
                FROM ingestion.observation o
                JOIN ingestion.organization_observation org ON org.observation_id = o.id
                LEFT JOIN ingestion.observation_document linked ON linked.observation_id = o.id
                WHERE o.batch_id = f.batch_id AND coalesce(linked.document_id, b.document_id) = f.document_id
            ) proof ON true
            LEFT JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = proof.id
            LEFT JOIN ingestion.organization_siren_claim claim ON claim.observation_id = proof.id AND claim.purpose = 'identity'
            """, new { source, key }), (claim, assertion) => claim with { Assertion = assertion },
            splitOn: nameof(FilingAssertion.Authority));

    internal Task<IEnumerable<string>> SharedKeysAsync(Guid batchId) =>
        db.QueryAsync<string>(Command("""
            SELECT DISTINCT f.record_key FROM ingestion.filing_edition f
            JOIN ingestion.filing_edition peer ON peer.notice_fingerprint = f.notice_fingerprint
            WHERE f.batch_id = @batchId AND (f.source, f.record_key) <> (peer.source, peer.record_key)
            """, new { batchId }));

    internal Task<bool> HasFilingsAsync(string source) =>
        db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.filing_edition WHERE source = @source)
            """, new { source }));

    internal Task SetStatusAsync(long[] ids, bool disputed, bool copy) =>
        db.ExecuteAsync(Command("""
            WITH changed AS (
                UPDATE ingestion.filing_edition
                SET active = @active, notice_disputed = @disputed, notice_copy = @copy
                WHERE id = ANY(@ids)
                RETURNING id
            )
            INSERT INTO knowledge.filing_notice_transition (edition_id, disputed, notice_copy)
            SELECT id, @disputed, @copy FROM changed
            """, new { ids, disputed, copy, active = !disputed && !copy }));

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
