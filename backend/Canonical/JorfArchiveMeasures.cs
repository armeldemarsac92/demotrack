using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class JorfArchiveMeasures(NpgsqlDataSource dataSource, IConfiguration configuration, JorfObservations jorf,
    JorfCatalogueReader catalogue, SnapshotStore snapshots, MobilityReadingPilot access, MobilityResponsesClient responses,
    DocumentResponsesRun run) : IEnrichmentProvider
{
    private const string DocumentVersion = "measure-article:1";
    private const string Ready = "analysis-ready";
    private const string CaptureVersion = "analysis-input:" + DocumentVersion;
    internal const int ExtractionVersion = 27;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(JorfConnector.MeasureSchema);

    public bool Enabled => configuration.GetValue<bool>("Canonical:JorfResponses:Enabled");
    public string Kind => JorfConnector.Source;

    public async Task<SnapshotResult> ImportAsync(string selector, JorfStockEdition? edition, CollectionLease? lease,
        CancellationToken token)
    {
        if (selector == "stock" || selector.StartsWith("stock:", StringComparison.Ordinal))
            edition ??= (await catalogue.ReadAsync(token)).StockEdition;
        var filename = edition?.Filename ?? selector;
        await using var connection = dataSource.CreateConnection();
        var data = await connection.QuerySingleOrDefaultAsync<byte[]>(new CommandDefinition("""
            SELECT snapshot FROM ingestion.jorf_analysis_archive WHERE (selector, filename) = (@selector, @filename)
            """, new { selector, filename }, cancellationToken: token));
        JorfSnapshot archive;
        if (data is null)
        {
            archive = await jorf.ReadArchiveAsync(selector, token, edition, captureMeasureArticles: true);
            if (archive.MeasureArticles is { Count: > 0 })
            {
                if (archive.RemovedNominalObjects is { Count: > 0 })
                {
                    var removals = JorfObservations.BuildSnapshot(archive with
                    {
                        Acts = [],
                        ReplacedArticles = [],
                        ReplacedTexts = []
                    }, token);
                    await snapshots.AcceptAsync(removals with
                    {
                        Document = removals.Document with { Version = removals.Document.Version + "-removals" }
                    }, token, lease);
                }
                await StageAsync(selector, filename, archive, lease, token);
            }
        }
        else
        {
            using var input = new MemoryStream(data);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            archive = await JsonSerializer.DeserializeAsync<JorfSnapshot>(gzip, cancellationToken: token)
                ?? throw new InvalidDataException("Archive d’analyse JORF manquante.");
        }

        if (archive.MeasureArticles is { Count: > 0 } articles)
        {
            var keys = articles.Select(article => InputKey(archive, article)).ToArray();
            var completed = (await connection.QueryAsync<Completed>(new CommandDefinition("""
                SELECT captured.external_id AS "Key",
                    CASE WHEN eligibility.withdrawn THEN NULL ELSE response.response_json END AS "Response",
                    eligibility.withdrawn AS "Withdrawn", (request.outcome <> 'openai-outcome-unknown'
                        AND request.next_attempt_at IS NULL AND request.lease_token IS NULL) IS TRUE AS "Failed"
                FROM ingestion.document AS captured
                JOIN knowledge.enrichment_request AS request
                    ON (request.kind, request.request_key, request.input_revision) =
                       ('jorf', captured.external_id, captured.id)
                LEFT JOIN LATERAL (
                    SELECT attempt.response_json
                    FROM knowledge.document_analysis_binding AS binding
                    JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                    WHERE (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                          (request.kind, request.request_key, request.input_revision, request.documentary_generation)
                      AND binding.withdrawn_at IS NULL AND attempt.status = 'response_received'
                      AND request.outcome = @Ready
                    ORDER BY binding.bound_at DESC LIMIT 1
                ) AS response ON true
                CROSS JOIN LATERAL (SELECT knowledge.document_analysis_withdrawn('jorf', NULL,
                    captured.external_id, @DocumentVersion, captured.sha256, NULL,
                    ARRAY(SELECT jsonb_array_elements_text(captured.analysis_input -> 'Aliases'))) AS withdrawn) AS eligibility
                WHERE captured.source = 'jorf' AND captured.version = @CaptureVersion
                  AND captured.external_id = ANY (@keys)
                """, new { keys, CaptureVersion, DocumentVersion, Ready }, cancellationToken: token)))
                .ToDictionary(item => item.Key, StringComparer.Ordinal);
            if (completed.Values.Any(item => item.Response is null && !item.Withdrawn && item.Failed))
                return new SnapshotResult(null, 0, "analysis-failed", 0);
            if (completed.Count != articles.Count || completed.Values.Any(item => item.Response is null && !item.Withdrawn))
                return new SnapshotResult(null, 0, "analysis-pending", 0);

            var additions = articles.SelectMany(article => completed[InputKey(archive, article)].Response is { } json
                ? JorfConnector.ReadMeasureResponse(article, DocumentResponsesRun.ReadCompletedText(json) ??
                    throw new InvalidDataException("Réponse JORF incomplète.")).Select(fact => (article.TextId, Fact: fact))
                : []).ToLookup(item => item.TextId, item => item.Fact, StringComparer.Ordinal);
            archive = archive with
            {
                Acts = archive.Acts.Select(act =>
                act with { Facts = act.Facts.Concat(additions[act.JorfText]).ToArray() }).ToArray()
            };
        }

        var result = await snapshots.AcceptAsync(JorfObservations.BuildSnapshot(archive, token), token, lease);
        if (result.Outcome is "accepted" or "unchanged" or "withdrawn" or "superseded")
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM ingestion.jorf_analysis_archive WHERE (selector, filename, sha256) = (@selector, @filename, @Sha256)
                """, new { selector, filename, archive.Document.Sha256 }, cancellationToken: token));
        return result;
    }

    private async Task StageAsync(string selector, string filename, JorfSnapshot archive,
        CollectionLease? lease, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            await JsonSerializer.SerializeAsync(gzip, archive, cancellationToken: token);
        var document = archive.Document;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES ('jorf') ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = 'jorf' FOR NO KEY UPDATE;
            """, transaction: transaction, cancellationToken: token));
        var aliases = await connection.QuerySingleAsync<string[]>(new CommandDefinition("""
            SELECT ingestion.document_withdrawal_keys('jorf', @ExternalId, @Version, @Sha256)
            """, new
        {
            document.ExternalId,
            document.Sha256,
            Version = $"rules:{ExtractionVersion}:{archive.Stock?.Selector ?? "daily"}"
        }, transaction, cancellationToken: token));
        var dates = archive.Acts.ToDictionary(act => act.JorfText, act => act.PublishedAt, StringComparer.Ordinal);
        var articles = archive.MeasureArticles!.Select(article =>
        {
            var payload = JsonSerializer.Serialize(new
            {
                article.TextId,
                article.ArticleId,
                article.Path,
                article.Title,
                article.Kind,
                article.Segments,
                archive.EditionOrder,
                PublishedOn = dates[article.TextId],
                ArchiveSha256 = document.Sha256,
                ArchiveVersion = $"rules:{ExtractionVersion}:{archive.Stock?.Selector ?? "daily"}",
                Aliases = aliases.Concat([article.TextId, article.ArticleId]).Distinct().ToArray()
            });
            return new
            {
                Key = InputKey(archive, article),
                article.Title,
                Url = $"https://www.legifrance.gouv.fr/jorf/article_jo/{article.ArticleId}",
                Payload = payload,
                Hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload))
            };
        }).ToArray();
        var sha = await connection.QuerySingleAsync<string>(new CommandDefinition("""
            INSERT INTO ingestion.jorf_analysis_archive AS old (selector, filename, sha256, snapshot)
            VALUES (@selector, @filename, @Sha256, @snapshot)
            ON CONFLICT (selector, filename) DO UPDATE SET sha256 = old.sha256 RETURNING sha256
            """, new { selector, filename, document.Sha256, snapshot = buffer.ToArray() }, transaction, cancellationToken: token));
        if (sha != document.Sha256)
            throw new InvalidDataException("L’archive JORF a changé pendant sa préparation.");
        await connection.ExecuteAsync(new CommandDefinition("""
            WITH captured AS (
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                    collected_at, sha256, analysis_input)
                SELECT 'jorf', item.key, @CaptureVersion, @Producer, item.title, item.url, @License,
                    @collectedAt, encode(item.hash, 'hex'), item.payload::jsonb
                FROM unnest(@keys, @titles, @urls, @payloads, @hashes::bytea[])
                    AS item(key, title, url, payload, hash)
                ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET collected_at = ingestion.document.collected_at
                RETURNING id, external_id, sha256
            )
            INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, documentary_input, priority)
            SELECT 'jorf', external_id, id, decode(sha256, 'hex'), @priority FROM captured
            ON CONFLICT (kind, request_key) DO NOTHING;

            INSERT INTO ingestion.collection_jorf_daily_issue (archive, edition_order, outcome)
            SELECT @filename, @EditionOrder, 'announced' WHERE @daily
            ON CONFLICT (archive) DO NOTHING
            """, new
        {
            CaptureVersion,
            document.Producer,
            document.License,
            filename,
            archive.EditionOrder,
            daily = archive.Stock is null,
            collectedAt = DateTimeOffset.Parse(document.CollectedAt, System.Globalization.CultureInfo.InvariantCulture),
            priority = archive.Stock is null ? 10 : 0,
            keys = articles.Select(item => item.Key).ToArray(),
            titles = articles.Select(item => item.Title).ToArray(),
            urls = articles.Select(item => item.Url).ToArray(),
            payloads = articles.Select(item => item.Payload).ToArray(),
            hashes = articles.Select(item => item.Hash).ToArray()
        }, transaction, cancellationToken: token));
        if (lease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
        await transaction.CommitAsync(token);
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        await using var connection = dataSource.CreateConnection();
        var captured = await connection.QuerySingleOrDefaultAsync<Captured>(new CommandDefinition("""
            SELECT captured.url, captured.sha256, captured.analysis_input::text AS "Payload",
                request.documentary_input AS "Fingerprint",
                ARRAY(SELECT jsonb_array_elements_text(captured.analysis_input -> 'Aliases')) AS "Aliases"
            FROM ingestion.document AS captured
            JOIN knowledge.enrichment_request AS request
                ON (request.kind, request.request_key, request.input_revision) = ('jorf', captured.external_id, captured.id)
            WHERE (request.request_key, request.input_revision, request.documentary_generation) =
                  (@RequestKey, @InputRevision, @DocumentaryGeneration)
              AND captured.version = @CaptureVersion
            """, new { claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration, CaptureVersion }, cancellationToken: token));
        if (captured is null)
            return new EnrichmentResult("superseded");
        var article = JsonSerializer.Deserialize<JorfMeasureArticle>(captured.Payload)
            ?? throw new InvalidDataException("Article JORF à analyser manquant.");
        var request = responses.PrepareDocument(JorfConnector.MeasureInstructions, JorfConnector.BuildMeasureInput(article),
            "jorf_decisions", Schema, "Direction de l’information légale et administrative (DILA)",
            "Licence ouverte Etalab 2.0");
        const string contract = "jorf-measure-v1";
        var input = new DocumentAnalysisInput(request?.ComputeSha256() ?? captured.Sha256, MobilityResponsesClient.Model,
            contract, "2", "1", null, default, captured.Url, captured.Sha256, DocumentVersion,
            MaySubmit: Enabled && (access.Region is "Europe" or "Global") && access.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) == true
                && !string.IsNullOrEmpty(access.ApiKey),
            InputDocumentId: claim.InputRevision, DocumentAliases: captured.Aliases.Cast<string>().ToArray(),
            DocumentaryInput: captured.Fingerprint);
        return await run.ReadAsync(claim, input, (_, _, _) => Task.FromResult(request),
            (_, json, _) =>
            {
                var text = DocumentResponsesRun.ReadCompletedText(json);
                if (text is null)
                    return Task.FromResult(new EnrichmentResult("openai-incomplete"));
                try
                {
                    JorfConnector.ReadMeasureResponse(article, text);
                }
                catch (InvalidDataException)
                {
                    return Task.FromResult(new EnrichmentResult("analysis-invalid-response"));
                }
                return Task.FromResult(new EnrichmentResult(Ready));
            }, token);
    }

    private static string InputKey(JorfSnapshot archive, JorfMeasureArticle article) =>
        $"{article.ArticleId}:{archive.Document.Sha256}";

    private sealed record Captured(string Url, string Sha256, string Payload, byte[] Fingerprint, Array Aliases);
    private sealed record Completed(string Key, string? Response, bool Withdrawn, bool Failed);
}
