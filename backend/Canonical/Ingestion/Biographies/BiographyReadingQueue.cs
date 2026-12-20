using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class BiographyReadingQueue
{
    internal sealed record Member(long Id, string Fingerprint, DateTime CapturedAt, int? Received, string BiographyId, bool Deferred);

    // Keep an incomplete edition under its own archive digest. If a new
    // collection carries the exact same authorized input it can take over.
    internal static Task PreserveAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, long[] members,
        CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.deferred_biography_notice(input_id, source, fingerprint, captured_at, received)
            SELECT m.id, c.source, c.fingerprint, c.captured_at, c.received
            FROM ingestion.biography_capture c
            CROSS JOIN LATERAL unnest(c.members) m(id)
            JOIN knowledge.enrichment_request request
              ON request.kind = 'document-admission' AND request.request_key = m.id::text
            WHERE c.source = @source AND c.ready AND NOT c.completed AND request.next_attempt_at IS NOT NULL
            ON CONFLICT DO NOTHING;

            DELETE FROM ingestion.deferred_biography_notice pending
            USING ingestion.document old
            WHERE pending.source = @source AND old.id = pending.input_id
              AND EXISTS (
                  SELECT FROM ingestion.document incoming
                  WHERE incoming.id = ANY(@members) AND incoming.sha256 = old.sha256
                    AND incoming.analysis_input - 'ArchiveSha256' = old.analysis_input - 'ArchiveSha256');
            """, new { source, members }, tx, cancellationToken: token));

    // Include both directions: the newest edition may itself supply the
    // missing target of a correction waiting in a previous collection.
    internal static async Task<Member[]> ReadAsync(NpgsqlConnection db, NpgsqlTransaction? tx, IConfiguration configuration,
        BiographyPublicationMapping publication, CancellationToken token)
    {
        if (publication.Anchor != BiographyEpisodeAnchor.CareerEntry)
            return [];

        var source = publication.Source;
        var members = (await db.QueryAsync<Member>(new CommandDefinition("""
            SELECT m.input_id AS "Id", m.fingerprint AS "Fingerprint", coalesce(p.captured_at,c.captured_at) AS "CapturedAt",
                p.received AS "Received", d.analysis_input->>'BiographyId' AS "BiographyId", p.input_id IS NOT NULL AS "Deferred"
            FROM ingestion.biography_reading_member m
            JOIN ingestion.biography_capture c ON c.source = m.source
            JOIN ingestion.available_document_reading d ON d.id = m.input_id AND d.source = m.source
            LEFT JOIN ingestion.deferred_biography_notice p ON p.input_id = m.input_id
            WHERE m.source = @source AND m.fingerprint = d.analysis_input->>'ArchiveSha256'
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = m.input_id)
              AND (p.input_id IS NOT NULL OR NOT c.completed AND EXISTS (
                  SELECT FROM knowledge.enrichment_request request
                  WHERE request.kind = 'document-admission' AND request.request_key = m.input_id::text
                    AND request.next_attempt_at IS NOT NULL))
            ORDER BY p.captured_at, m.fingerprint COLLATE "C", m.input_id
            """, new { source }, tx, cancellationToken: token))).ToArray();
        if (members.Length == 0)
            return [];
        var allowed = await BiographyCapture.AllowedAsync(db, configuration, source, members.Select(m => m.Id).ToArray(), token, tx);
        return members.Where(m => allowed.Contains(m.Id)).ToArray();
    }

    internal static async Task DiscardWithdrawnAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, CancellationToken token)
    {
        var deferred = (await db.QueryAsync<long>(new CommandDefinition("""
            SELECT input_id FROM ingestion.deferred_biography_notice WHERE source = @source
            """, new { source }, tx, cancellationToken: token))).ToArray();
        if (deferred.Length == 0)
            return;
        var withdrawn = await BiographyCaptureRepository.WithdrawnMembersAsync(db, tx, source, deferred, token);
        if (withdrawn.Length == 0)
            return;
        await DocumentAdmission.FinishAsync(db, tx, withdrawn, "withdrawn", token);
        await CompleteAsync(db, tx, withdrawn, token);
    }

    internal static Task CompleteAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] members, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM ingestion.deferred_biography_notice WHERE input_id = ANY(@members)
            """, new { members }, tx, cancellationToken: token));
}
