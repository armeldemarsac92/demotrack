using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal sealed record BiographyCaptureState
{
    public DateTime CapturedAt { get; init; }
    public string Fingerprint { get; init; } = "";
    public long[] Members { get; init; } = [];
    public string[] Gone { get; init; } = [];
    public int Received { get; init; }
    public bool Ready { get; init; }
    public bool Completed { get; init; }
    public string? CorrectionFingerprint { get; init; }
    public DateTime? NextPublication { get; init; }

    internal bool PublicationDue(DateOnly today) => NextPublication <= today.ToDateTime(TimeOnly.MinValue);
    internal bool NeedsReading(DateOnly today) => Ready && !Completed || PublicationDue(today);
}

internal sealed record BiographyReadingDocument(long Id, string Sha256, string InputSha256, string Input, string Url, DateTime? Publication);
internal sealed record BiographyReadingAnswer(Guid AttemptId, string Facts, string Raw);
internal sealed record PendingBiographyNotice(long DocumentId, string Sha256, BiographyNotice Notice);
internal sealed record PendingBiographyManifest(Guid CaptureId, DateTime CapturedAt, long Revision, PendingBiographyNotice[] Notices);

internal static class BiographyCaptureRepository
{
    internal static Task<BiographyCaptureState?> ReadCaptureAsync(NpgsqlConnection db, NpgsqlTransaction? tx, string source, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<BiographyCaptureState>(new CommandDefinition("""
            SELECT captured_at AS CapturedAt, fingerprint, members, gone, received, ready, completed,
                   correction_fingerprint AS CorrectionFingerprint, next_publication::timestamp AS NextPublication FROM ingestion.biography_capture WHERE source = @source
            """, new { source }, tx, cancellationToken: token));

    internal static Task<DocumentApproval?> ReadApprovalAsync(NpgsqlConnection db, NpgsqlTransaction tx, long id, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
            SELECT id AS DocumentId, sha256, input_sha256 AS InputSha256 FROM ingestion.available_document_reading WHERE id = @id
            """, new { id }, tx, cancellationToken: token));

    internal static Task<long> InsertDocumentAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, string externalId,
        SourceDocument document, string version, string[] aliases, string? input, CancellationToken token, string? publicKey = null) =>
        db.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                collected_at, published_on, sha256, analysis_input, withdrawal_aliases, public_key)
            VALUES (@source, @id, @version, @Producer, @Title, @Url, @License, @collectedAt, @publishedOn,
                @Sha256, @input::jsonb, @aliases, @publicKey)
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
            RETURNING id
            """, new
        {
            source,
            id = externalId,
            version,
            document.Producer,
            document.Title,
            document.Url,
            document.License,
            collectedAt = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime(),
            publishedOn = Day(document.PublishedAt)?.ToDateTime(TimeOnly.MinValue),
            document.Sha256,
            input,
            aliases,
            publicKey
        }, tx,
            cancellationToken: token));

    internal static async Task WithdrawGoneAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, string[] gone, CancellationToken token)
    {
        if (gone.Length == 0)
            return;
        var withdrawals = new WithdrawalRechecks(db, tx, token);
        await withdrawals.RememberAsync();
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @source, 'document', key FROM unnest(@gone) key ON CONFLICT DO NOTHING
            """, new { source, gone }, tx, cancellationToken: token));
        await withdrawals.RefreshAsync();
    }

    internal static Task RefreshCaptureTimeAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, DateTimeOffset collectedAt, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("UPDATE ingestion.biography_capture SET captured_at = @collectedAt WHERE source = @source",
            new { source, collectedAt = collectedAt.ToUniversalTime() }, tx, cancellationToken: token));

    internal static async Task<ILookup<string, (string Id, string Url, string Key)>> ReadHistoryAsync(NpgsqlConnection db,
        NpgsqlTransaction tx, string source, string[] ids, CancellationToken token) =>
        (await db.QueryAsync<(string Id, string Url, string Key)>(new CommandDefinition("""
            SELECT DISTINCT analysis_input->>'BiographyId', url, external_id FROM ingestion.document WHERE source = @source
              AND analysis_input ? 'BiographyId'
            UNION
            SELECT DISTINCT n.id, d.url, d.external_id
            FROM ingestion.document d CROSS JOIN unnest(@ids) n(id)
            WHERE d.source = @source AND n.id = ANY(d.withdrawal_aliases)
            UNION
            SELECT DISTINCT split_part(substr(p.source_entity_id, length('biographies:person:') + 1), ':holder:', 1), d.url, d.external_id
            FROM ingestion.person_observation p JOIN ingestion.batch b ON b.id = p.batch_id
            JOIN ingestion.observation_document l ON l.observation_id = p.observation_id
            JOIN ingestion.document d ON d.id = l.document_id
            WHERE b.source = @source AND starts_with(p.source_entity_id, 'biographies:person:')
            """, new { source, ids }, tx, cancellationToken: token))).ToLookup(x => x.Id, StringComparer.Ordinal);

    internal static async Task<HashSet<(string Scope, string Key)>> ReadWithdrawalsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        string source, CancellationToken token) =>
        (await db.QueryAsync<(string Scope, string Key)>(new CommandDefinition(
            "SELECT scope, external_id FROM ingestion.withdrawal WHERE source = @source", new { source }, tx,
            cancellationToken: token))).ToHashSet();

    internal static Task StageCaptureAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, DateTimeOffset collectedAt,
        string fingerprint, long[] members, string[] gone, int received, bool ready, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.biography_capture(source, captured_at, fingerprint, members, gone, received, ready)
            VALUES (@source, @collectedAt, @fingerprint, @members, @gone, @received, @ready)
            ON CONFLICT (source) DO UPDATE SET captured_at = EXCLUDED.captured_at, fingerprint = EXCLUDED.fingerprint,
                members = EXCLUDED.members, gone = EXCLUDED.gone, received = EXCLUDED.received, ready = EXCLUDED.ready,
                completed = false
            """, new { source, collectedAt = collectedAt.ToUniversalTime(), fingerprint, members, gone, received, ready },
            tx, cancellationToken: token));

    internal static Task<IEnumerable<(long Id, string Json)>> ReadAllowedInputsAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        string source, long[] ids, CancellationToken token) =>
        db.QueryAsync<(long Id, string Json)>(new CommandDefinition("""
            SELECT d.id, d.analysis_input::text FROM ingestion.biography_reading_member c
            JOIN ingestion.available_document_reading d ON d.id = c.input_id
            WHERE c.source = @source AND d.source = @source AND d.id = ANY(@ids) AND d.sha256 = d.analysis_input->>'Sha256'
              AND c.fingerprint = d.analysis_input->>'ArchiveSha256'
            """, new { source, ids }, tx, cancellationToken: token));

    internal static async Task<(string Permalink, string Publication)[]> ReadBercyPermalinksAsync(NpgsqlConnection db,
        NpgsqlTransaction tx, CancellationToken token) =>
        (await db.QueryAsync<(string Permalink, string Publication)>(new CommandDefinition(
            "SELECT permalink_key, publication_key FROM ingestion.bercy_publication_permalink", transaction: tx,
            cancellationToken: token))).ToArray();

    internal static Task ReserveBercyPermalinksAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        (string Permalink, string Publication)[] keys, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.bercy_publication_permalink (permalink_key, publication_key)
            SELECT * FROM unnest(@permalinks, @publications) ON CONFLICT DO NOTHING
            """, new { permalinks = keys.Select(k => k.Permalink).ToArray(), publications = keys.Select(k => k.Publication).ToArray() },
            tx, cancellationToken: token));

    internal static bool IsReadingMember(NpgsqlConnection db, string source, string fingerprint, long id) =>
        db.ExecuteScalar<bool>("""
            SELECT EXISTS (SELECT FROM ingestion.biography_reading_member WHERE source = @source
                AND fingerprint = @fingerprint AND @id = input_id)
            """, new { source, fingerprint, id });

    internal static async Task FinishPublicationAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, Guid? batchId,
        bool completed, string correctionFingerprint, CancellationToken token)
    {
        var due = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
            SELECT min(p.effective_from)::timestamp FROM ingestion.position_observation p
            JOIN ingestion.observation_document document ON document.observation_id = p.observation_id
            JOIN ingestion.biography_capture capture ON capture.source = @source AND document.document_id = ANY(capture.members)
            WHERE p.batch_id = @BatchId AND p.temporal_status = 'planned'
            """, new { BatchId = batchId, source }, tx, cancellationToken: token));
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.biography_capture SET completed = @completed, next_publication = @due, correction_fingerprint = @correctionFingerprint WHERE source = @source
            """, new { source, due, completed, correctionFingerprint }, tx, cancellationToken: token));
    }

    internal static Task FinishManifestAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, DateTimeOffset collectedAt,
        string fingerprint, string[] gone, int received, CancellationToken token, bool pending) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.biography_capture(source, captured_at, fingerprint, members, gone, received, ready, completed)
            VALUES (@source, @collectedAt, @fingerprint, '{}', @gone, @Received, false, @completed)
            ON CONFLICT (source) DO UPDATE SET captured_at = EXCLUDED.captured_at, fingerprint = EXCLUDED.fingerprint,
                gone = EXCLUDED.gone, received = EXCLUDED.received, completed = EXCLUDED.completed
            """, new { source, collectedAt = collectedAt.ToUniversalTime(), fingerprint, gone, Received = received, completed = !pending },
            tx, cancellationToken: token));

    internal static async Task<PendingBiographyManifest?> ReadPendingManifestAsync(NpgsqlConnection db,
        NpgsqlTransaction? tx, CancellationToken token)
    {
        var rows = (await db.QueryAsync<(Guid CaptureId, DateTime CapturedAt, long Revision, long DocumentId, string Sha256, string Notice)>(
            new CommandDefinition("""
                SELECT p.capture_id, c.captured_at, s.revision, d.id, d.sha256, p.notice::text
                FROM ingestion.available_pending_biography_manifest p
                JOIN ingestion.document d ON d.id = p.input_id
                JOIN ingestion.biography_capture c ON c.source = d.source AND NOT c.completed
                JOIN ingestion.source s ON s.key = c.source
                ORDER BY d.id
                """, transaction: tx, cancellationToken: token))).ToArray();
        if (rows.Length == 0)
            return null;
        var first = rows[0];
        return new(first.CaptureId, first.CapturedAt, first.Revision, rows.Select(row =>
            new PendingBiographyNotice(row.DocumentId, row.Sha256, JsonSerializer.Deserialize<BiographyNotice>(row.Notice)!)).ToArray());
    }

    internal static async Task<bool> ReplacePendingManifestAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        IReadOnlyList<(long DocumentId, BiographyNotice Notice)> pending, CancellationToken token)
    {
        await db.ExecuteAsync(new CommandDefinition("DELETE FROM ingestion.pending_biography_manifest",
            transaction: tx, cancellationToken: token));
        if (pending.Count == 0)
            return false;
        var captureId = Guid.NewGuid();
        foreach (var item in pending)
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.pending_biography_manifest (capture_id, input_id, notice)
                VALUES (@captureId, @DocumentId, @notice::jsonb)
                """, new { captureId, item.DocumentId, notice = JsonSerializer.Serialize(item.Notice) }, tx, cancellationToken: token));
        await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM ingestion.pending_biography_manifest pending
            WHERE NOT EXISTS (SELECT FROM ingestion.available_pending_biography_manifest allowed WHERE allowed.input_id = pending.input_id)
            """, transaction: tx, cancellationToken: token));
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS (SELECT FROM ingestion.pending_biography_manifest)",
            transaction: tx, cancellationToken: token));
    }

    internal static Task<IEnumerable<BiographyReadingDocument>> ReadMembersAsync(NpgsqlConnection db, string source, long[] members, CancellationToken token) =>
        db.QueryAsync<BiographyReadingDocument>(new CommandDefinition("""
            SELECT d.id, d.sha256, d.input_sha256 AS InputSha256, d.analysis_input::text AS input, doc.url,
                   doc.published_on::timestamp AS publication
            FROM ingestion.available_document_reading d JOIN ingestion.document doc USING (id)
            WHERE d.id = ANY(@members) AND d.source = @source
            ORDER BY d.id
            """, new { members, source }, cancellationToken: token));

    internal static async Task<long[]> WithdrawnMembersAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, long[] members,
        CancellationToken token) =>
        (await db.QueryAsync<long>(new CommandDefinition("""
            SELECT d.id FROM ingestion.document d WHERE d.id = ANY(@members) AND d.source = @source AND (
                EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = d.id)
                OR EXISTS (SELECT FROM ingestion.document_reading_restriction r WHERE r.id = d.id)
                OR EXISTS (SELECT FROM ingestion.legacy_reading_restriction r WHERE r.id = d.id)
                OR EXISTS (SELECT FROM ingestion.withdrawal w WHERE w.source = d.source AND w.scope = 'observation'
                    AND ('observation:' || w.external_id) = ANY(d.withdrawal_aliases)))
            """, new { members, source }, tx, cancellationToken: token))).ToArray();

    internal static Task<BiographyReadingAnswer?> ReadAnswerAsync(NpgsqlConnection db, DocumentApproval approval, string request, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<BiographyReadingAnswer>(new CommandDefinition("""
            SELECT n.attempt_id AS AttemptId, n.facts::text, raw.anchored_facts::text AS raw
            FROM knowledge.document_normalized_facts n
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
            WHERE (n.document_id, n.sha256, n.input_sha256, n.request_key) = (@DocumentId, @Sha256, @InputSha256, @request)
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, request }, cancellationToken: token));
}
