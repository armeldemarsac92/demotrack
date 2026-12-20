using System.Globalization;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.Ingestion.ProfessionalPublication;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ProfessionalPublicationRepository(NpgsqlConnection db, NpgsqlTransaction tx)
{
    internal sealed record Metadata(string ExternalId, string Version, string Producer, string Title, string Url,
        string License, string CollectedAt, string? PublishedOn, string Sha256);

    internal async Task<bool> CaptureAsync(string source, SourceDocument document, string version, string[] aliases,
        string? input, CancellationToken token)
    {
        var args = new
        {
            source,
            document.ExternalId,
            document.Producer,
            document.Title,
            document.Url,
            License = string.IsNullOrWhiteSpace(document.License) ? "Droits non spécifiés" : document.License,
            Collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture).ToUniversalTime(),
            Published = DateTimeOffset.TryParse(document.PublishedAt, CultureInfo.InvariantCulture, out var date)
                ? DateOnly.FromDateTime(date.Date).ToDateTime(TimeOnly.MinValue) : (DateTime?)null,
            document.Sha256,
            version,
            aliases,
            input
        };
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                collected_at, published_on, sha256, withdrawal_aliases, analysis_input)
            SELECT @source, @ExternalId, @version, @Producer, @Title, @Url, @License, @Collected,
                   @Published, @Sha256, @aliases, @input::jsonb
            WHERE NOT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source AND scope = 'document'
                AND external_id = ANY(ingestion.edition_keys(@source, @ExternalId, @version, @Sha256, @Url) || @aliases))
            ON CONFLICT (source, external_id, version, sha256) DO NOTHING;
            """, args, tx, cancellationToken: token));
        var approval = await db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
            SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256"
            FROM ingestion.available_document_reading d JOIN ingestion.document base USING (id)
            WHERE (d.source, base.external_id, base.version, d.sha256) = (@source, @ExternalId, @version, @Sha256)
            """, args, tx, cancellationToken: token));
        if (approval is not null)
            await DocumentAdmission.ScheduleAsync(db, tx, approval, token);
        return approval is not null;
    }

    internal static Task<DocumentApproval?> ApprovalAsync(NpgsqlConnection db, long id, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
                SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading WHERE id = @Id
                """, new { id }, cancellationToken: token));

    internal sealed record Work(long Id, string? Json, string Version);

    internal static async Task<IEnumerable<Work>> ResumeDueAsync(NpgsqlConnection db,
        string source, IConfigurationSection[] grants, CancellationToken token)
    {
        var due = (await DocumentAdmission.DueAsync(db, source, "GrantId", "ArchiveSha256", grants, token, independentQuestions: true))
            .DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        if (due.Count == 0)
            return [];

        // Keep the admission queue's eligibility rules and resume the oldest due work first.
        var ids = await db.QueryAsync<(long Id, string Version)>(new CommandDefinition("""
            SELECT input_revision, xmin::text FROM knowledge.enrichment_request
            WHERE kind = 'document-admission' AND input_revision = ANY(@ids)
                AND (next_attempt_at <= statement_timestamp() OR outcome = 'publication-pending')
            ORDER BY next_attempt_at NULLS FIRST, input_revision
            """, new { ids = due.Keys.ToArray() }, cancellationToken: token));
        return ids.Select(row => new Work(row.Id, due[row.Id].Json, row.Version));
    }

    // This transaction-local comparison never leaves the current processing pass.
    // A worker that read fewer answers cannot restore pending work after another committed.
    internal Task<bool> IsCurrentAsync(Work work, CancellationToken token) =>
        db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.enrichment_request
                WHERE kind = 'document-admission' AND request_key = @Id::text AND input_revision = @Id
                  AND xmin::text = @Version FOR UPDATE)
            """, work, tx, cancellationToken: token));

    internal static Task DeferReadingAsync(NpgsqlConnection db, long id, string outcome, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request
            SET outcome = @outcome, next_attempt_at = statement_timestamp() + interval '15 minutes'
            WHERE kind = 'document-admission' AND request_key = @id::text AND input_revision = @id
              AND admission_event_id IS NULL
              AND (next_attempt_at <= statement_timestamp() OR outcome = 'publication-pending')
            """, new { id, outcome }, cancellationToken: token));

    internal async Task<bool> ValidAsync(Verification[] verifications, CancellationToken token)
    {
        foreach (var verification in verifications)
            if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT FROM knowledge.document_analysis_binding b JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                    JOIN knowledge.enrichment_request q ON (q.kind,q.request_key,q.input_revision) =
                        ('document-facts',substr(b.request_key,9),b.input_document_id)
                    WHERE q.outcome = 'verified' AND q.documentary_generation = a.conversion_generation
                    AND a.conversion_generation = @Generation AND a.status = 'response_received'
                    AND (b.input_document_id,b.request_key,b.attempt_id) = (@DocumentId,@Request,@Attempt)
                    AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL AND a.contract_version = 'verified-decisions-v1'
                    AND encode(sha256(convert_to(a.anchored_facts::text,'UTF8')),'hex') = @FactsSha256 FOR SHARE OF b,a,q)
                """, verification, tx, cancellationToken: token)))
                return false;
        return true;
    }

    internal Task<Metadata?> MetadataAsync(DocumentApproval approval, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<Metadata>(new CommandDefinition("""
            SELECT d.external_id AS "ExternalId", d.version AS "Version", d.producer AS "Producer", d.title AS "Title", d.url AS "Url",
                d.license AS "License", d.collected_at::text AS "CollectedAt", d.published_on::text AS "PublishedOn", d.sha256 AS "Sha256"
            FROM ingestion.document d
            WHERE d.id = @DocumentId FOR SHARE OF d
            """, approval, tx, cancellationToken: token));

    internal Task<SnapshotResult?> AcceptedAsync(string source, string scope, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition("""
            SELECT b.id AS "BatchId", b.revision AS "Revision", 'unchanged' AS "Outcome", 0 AS "Observations"
            FROM ingestion.source_scope s
            JOIN ingestion.batch b ON (b.source,b.publication_scope,b.revision) = (s.source,s.scope,s.revision)
            JOIN ingestion.professional_publication_receipt r ON r.batch_id = b.id
            WHERE (s.source,s.scope) = (@source,@scope)
            """, new { source, scope }, tx, cancellationToken: token));

    internal Task ClassifyAsync(long documentId, string[] holders, CancellationToken token, bool initial = false) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.publication_review AS work(input_id, pending_holders)
            SELECT @documentId, @holders
            WHERE NOT @initial OR (
                NOT EXISTS (SELECT FROM ingestion.professional_publication_receipt WHERE input_id = @documentId)
                AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = @documentId))
            ON CONFLICT (input_id) DO UPDATE SET pending_holders = EXCLUDED.pending_holders
            WHERE NOT @initial AND work.pending_holders IS DISTINCT FROM EXCLUDED.pending_holders
            """, new { documentId, holders, initial }, tx, cancellationToken: token));

    internal async Task RecordAsync(Guid batchId, long documentId, string publicationKey, string occurrenceKey,
        string request, Review review, CancellationToken token)
    {
        var readings = review.Verifications!.Select(v => (v.DocumentId, v.Request, v.Attempt)).ToList();
        readings.Add((documentId, request, review.AttemptId));
        if (review.Publisher is { } publisher)
            readings.Add((publisher.DocumentId, publisher.Request, publisher.AttemptId));

        var bound = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            INSERT INTO ingestion.professional_publication_receipt(batch_id,input_id,publication_key,publisher_id,occurrence_key)
            VALUES (@BatchId,@DocumentId,@publicationKey,@PublisherId,@occurrenceKey);
            UPDATE ingestion.batch SET native_publication = true WHERE id = @BatchId;
            INSERT INTO ingestion.observation_document(observation_id,document_id)
            SELECT o.id, @PublisherId FROM ingestion.observation o WHERE o.batch_id = @BatchId AND o.kind = 'organization'
                AND @PublisherId::bigint IS NOT NULL
            ON CONFLICT (observation_id) DO UPDATE SET document_id = EXCLUDED.document_id;
            WITH direct AS MATERIALIZED (
                SELECT b.binding_id, b.input_document_id, a.raw_attempt_id
                FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                JOIN unnest(@documents, @requests, @attempts) r(document_id, request_key, attempt_id)
                  ON (b.input_document_id,b.request_key,b.attempt_id) = (r.document_id,r.request_key,r.attempt_id)
                WHERE b.withdrawn_at IS NULL FOR SHARE OF b
            ), extracts AS (
                SELECT raw.binding_id FROM direct d
                JOIN knowledge.document_analysis_binding raw
                  ON (raw.input_document_id, raw.attempt_id) = (d.input_document_id, d.raw_attempt_id)
                WHERE raw.withdrawn_at IS NULL FOR SHARE OF raw
            ), supports AS (
                INSERT INTO knowledge.position_review_binding(batch_id, binding_id)
                SELECT @BatchId, binding_id FROM direct
                UNION SELECT @BatchId, binding_id FROM extracts
                RETURNING binding_id
            ), first_release AS (
                UPDATE knowledge.document_analysis_binding
                SET admitted_batch_id = @BatchId, admitted_at = statement_timestamp()
                WHERE binding_id IN (SELECT binding_id FROM direct)
                  AND admitted_batch_id IS NULL AND input_document_id = @DocumentId
            )
            SELECT count(*) FROM supports
            """, new
        {
            batchId,
            documentId,
            publicationKey,
            occurrenceKey,
            PublisherId = review.Publisher?.DocumentId,
            documents = readings.Select(r => r.DocumentId).ToArray(),
            requests = readings.Select(r => r.Request).ToArray(),
            attempts = readings.Select(r => r.Attempt).ToArray()
        }, tx, cancellationToken: token));
        var extracts = review.Publisher is null ? 1 : 2;
        if (bound != readings.Count + extracts)
            throw new InvalidDataException("Le reçu ne couvre pas toutes les lectures de l’attribution.");
    }
}
