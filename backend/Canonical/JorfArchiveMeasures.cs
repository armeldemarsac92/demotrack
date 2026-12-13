using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class JorfArchiveMeasures(NpgsqlDataSource dataSource, IConfiguration configuration, JorfConnector jorf,
    JorfCatalogueReader catalogue, SnapshotStore snapshots, MobilityReadingPilot access, MobilityResponsesClient responses,
    DocumentResponsesRun run) : IEnrichmentProvider
{
    private const string DocumentVersion = "measure-article:1";
    private const string Ready = "analysis-ready";
    private const string CaptureVersion = "analysis-input:" + DocumentVersion;
    private const int ArticleBatchSize = 512;
    private static readonly JsonElement MeasureSchema = JsonSerializer.Deserialize<JsonElement>(JorfConnector.MeasureSchema);
    private static readonly JsonElement InstitutionalSchema = JsonSerializer.Deserialize<JsonElement>(JorfConnector.InstitutionalSchema);
    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Kind => JorfConnector.Source;

    public async Task<SnapshotResult> ImportAsync(string selector, JorfStockEdition? edition, CollectionLease? lease,
        CancellationToken token)
    {
        await using var connection = dataSource.CreateConnection();
        var selection = JorfConnector.ReadStockArticleSelection(selector);
        if (selection is null && selector.StartsWith(JorfConnector.StockArticlesPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Indiquez les identifiants d’articles JORF séparés par des virgules.", nameof(selector));

        SnapshotStore.JorfStockBase? stockBase = null;
        string filename;
        if (selection is not null)
        {
            var prefix = JorfConnector.StockArticlesPrefix + SnapshotStore.JorfStockSelectionHash(selection) + ":";
            var queued = await connection.QuerySingleOrDefaultAsync<StagedSelection>(new CommandDefinition("""
                SELECT selector, filename FROM ingestion.jorf_analysis_archive WHERE selector LIKE @pattern
                """, new { pattern = prefix + "%" }, cancellationToken: token));
            if (queued is not null)
            {
                (selector, filename) = (queued.Selector, queued.Filename);
            }
            else
            {
                stockBase = await SnapshotStore.ReadJorfStockBaseAsync(connection, null, token);
                if (stockBase is null || !SnapshotStore.TryReadJorfStockEdition(stockBase, out var pinnedEdition))
                    return new SnapshotResult(null, stockBase?.Revision ?? 0, "invalid-edition", 0);
                if (stockBase.Withdrawn)
                    return new SnapshotResult(null, stockBase.Revision, "withdrawn", 0);

                edition = pinnedEdition;
                filename = pinnedEdition.Filename;
                selector = prefix + stockBase.Id.ToString("D");
            }
        }
        else
        {
            if (selector == "stock" || selector.StartsWith("stock:", StringComparison.Ordinal))
                edition ??= (await catalogue.ReadAsync(token)).StockEdition;
            filename = edition?.Filename ?? selector;
        }

        var staged = await ReadStagedAsync(connection, selector, filename, token);
        if (selection is null && staged?.Outcome is { } waiting)
            return new SnapshotResult(null, 0, waiting, 0);

        JorfSnapshot archive;
        Array? stagedKeys = null;
        if (staged is null)
        {
            if (selection is not null && stockBase is null)
                return new SnapshotResult(null, 0, "analysis-pending", 0);

            archive = selector == "stock" || selection is not null
                ? await jorf.ReadFullStockAsync(token, edition)
                : await jorf.ReadAsync(selector, token, edition);
            if (selection is not null)
            {
                if (archive.Document.Sha256 != stockBase!.Sha256 || archive.Document.Url != stockBase.Url ||
                    archive.EditionOrder != stockBase.EditionOrder)
                    throw new InvalidDataException("Le fichier de stock JORF ne correspond pas à l’édition complète acceptée.");
                archive = SelectStockArticles(archive, stockBase.Id, selection);
            }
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
                if (await StageAsync(selector, filename, archive, lease, token) is { } outcome)
                    return new SnapshotResult(null, 0, outcome, 0);
            }
        }
        else
        {
            var data = await connection.QuerySingleOrDefaultAsync<StagedArchive>(new CommandDefinition("""
                SELECT snapshot, article_keys AS "ArticleKeys" FROM ingestion.jorf_analysis_archive
                WHERE (selector, filename, sha256) = (@selector, @filename, @Sha256)
                """, new { selector, filename, staged.Sha256 }, cancellationToken: token));
            if (data is null)
                return new SnapshotResult(null, 0, "analysis-pending", 0);
            stagedKeys = data.ArticleKeys;
            using var input = new MemoryStream(data.Snapshot);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            archive = await JsonSerializer.DeserializeAsync<JorfSnapshot>(gzip, cancellationToken: token)
                ?? throw new InvalidDataException("Archive d’analyse JORF manquante.");
            if (archive.Document.Sha256 != staged.Sha256 || archive.MeasureArticles is not { Count: > 0 })
                throw new InvalidDataException("Archive d’analyse JORF incohérente.");

            if (selection is not null)
            {
                if (archive.StockArticleBaseId is not { } baseId ||
                    selector != JorfConnector.StockArticlesPrefix + SnapshotStore.JorfStockSelectionHash(selection) + $":{baseId:D}" ||
                    !archive.MeasureArticles.Select(article => article.ArticleId).SequenceEqual(selection, StringComparer.Ordinal) ||
                    archive.Document.Url != JorfConnector.ExportBaseUrl + filename)
                    throw new InvalidDataException("Sélection d’articles du stock JORF incohérente.");

                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                await LockSourceAsync(connection, transaction, token);
                var invalid = await SnapshotStore.ValidateJorfStockArticlesAsync(
                    JorfObservations.BuildSnapshot(archive, token), connection, transaction, token);
                await transaction.CommitAsync(token);
                if (invalid is not null)
                {
                    await ClearStagedAsync(connection, selector, filename, archive.Document.Sha256!, token);
                    return new SnapshotResult(null, 0, invalid, 0);
                }
                if (staged.Outcome is { } outcome)
                    return new SnapshotResult(null, 0, outcome, 0);
            }
        }

        if (archive.MeasureArticles is { Count: > 0 } articles)
        {
            var snapshotKeys = articles.Select(article => InputKey(archive, article)).ToArray();
            if (stagedKeys is not null && !stagedKeys.Cast<string>().SequenceEqual(snapshotKeys, StringComparer.Ordinal))
                throw new InvalidDataException("Articles de l’archive d’analyse JORF incohérents.");
            if (stagedKeys is null)
            {
                if (staged is not null)
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE ingestion.jorf_analysis_archive SET article_keys = @snapshotKeys
                        WHERE (selector, filename, sha256) = (@selector, @filename, @Sha256) AND article_keys IS NULL
                        """, new { selector, filename, staged.Sha256, snapshotKeys }, cancellationToken: token));
                var current = await ReadStagedAsync(connection, selector, filename, token);
                if (current is null || current.Sha256 != archive.Document.Sha256 || current.Outcome is not null)
                    return new SnapshotResult(null, 0, current?.Outcome ?? "analysis-pending", 0);
            }

            var facts = new Dictionary<string, List<JorfFact>>(StringComparer.Ordinal);
            foreach (var group in articles.Chunk(ArticleBatchSize))
            {
                var completed = await ReadArticleStatusAsync(connection, group.Select(article => InputKey(archive, article)).ToArray(), token);
                var failure = completed.Values.FirstOrDefault()?.Outcome;
                if (failure is not null || completed.Count != group.Length)
                    return new SnapshotResult(null, 0, failure ?? "analysis-pending", 0);
                foreach (var article in group)
                {
                    var analysis = completed[InputKey(archive, article)];
                    if (analysis.Withdrawn)
                        continue;
                    if (!facts.TryGetValue(article.TextId, out var additional))
                        facts.Add(article.TextId, additional = []);
                    additional.AddRange(ReadMeasureFacts(article, analysis));
                }
            }
            archive = archive with
            {
                Acts = archive.Acts.Select(act => facts.TryGetValue(act.JorfText, out var additional)
                    ? AddMeasureFacts(act, additional) : act).ToArray()
            };
        }

        var result = await snapshots.AcceptAsync(JorfObservations.BuildSnapshot(archive, token), token, lease);
        if (result.Outcome is "accepted" or "unchanged" or "withdrawn" or "superseded" or "preserved-current-edition")
            await ClearStagedAsync(connection, selector, filename, archive.Document.Sha256!, token);
        return result;
    }

    internal static JorfAct AddMeasureFacts(JorfAct act, IReadOnlyList<JorfFact> additional) => act with
    {
        Facts = act.Facts.Concat(act.GovernmentActArticleIds is null ? additional : additional.Select(fact =>
            fact with { GovernmentActSilent = fact is { Kind: "nomination", EffectiveAt: null } })).ToArray()
    };

    internal static JorfSnapshot SelectStockArticles(JorfSnapshot archive, Guid baseId, string[] selection)
    {
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        var articles = archive.MeasureArticles?.Where(article => selected.Contains(article.ArticleId))
            .OrderBy(article => article.ArticleId, StringComparer.Ordinal).ToArray() ?? [];
        if (!articles.Select(article => article.ArticleId).SequenceEqual(selection, StringComparer.Ordinal))
            throw new InvalidDataException("Un article sélectionné ne correspond à aucune capture d’analyse dans le stock JORF accepté.");

        var textIds = articles.Select(article => article.TextId).ToHashSet(StringComparer.Ordinal);
        var acts = archive.Acts.Where(act => textIds.Contains(act.JorfText)).Select(act => act with
        {
            Facts = act.Facts.Where(fact => selected.Contains(fact.ArticleId)).ToArray()
        }).ToArray();
        return archive with { Acts = acts, MeasureArticles = articles, StockArticleBaseId = baseId };
    }

    private static Task ClearStagedAsync(NpgsqlConnection connection, string selector, string filename, string sha256,
        CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM ingestion.jorf_analysis_archive WHERE (selector, filename, sha256) = (@selector, @filename, @sha256)
            """, new { selector, filename, sha256 }, cancellationToken: token));

    private static Task<Staged?> ReadStagedAsync(NpgsqlConnection connection, string selector, string filename,
        CancellationToken token) => connection.QuerySingleOrDefaultAsync<Staged>(new CommandDefinition($"""
            WITH staged AS (
                SELECT sha256, article_keys FROM ingestion.jorf_analysis_archive
                WHERE (selector, filename) = (@selector, @filename)
            ), requested AS (SELECT article_keys AS keys FROM staged),
            {ArticleStatusSql}
            SELECT staged.sha256, summary.outcome FROM staged CROSS JOIN summary
            """, new { selector, filename, CaptureVersion, DocumentVersion, Ready }, cancellationToken: token));

    private const string ArticleStatusSql = """
            status AS NOT MATERIALIZED (
                SELECT captured.id AS document_id, desired.key,
                    CASE WHEN NOT eligibility.withdrawn THEN response.attempt_id END AS attempt_id,
                    eligibility.withdrawn, (captured.id IS NOT NULL
                        AND request.outcome NOT IN ('openai-outcome-unknown', 'openai-batch-pending')
                        AND request.next_attempt_at IS NULL AND request.lease_token IS NULL) IS TRUE AS failed
                FROM requested
                CROSS JOIN LATERAL unnest(requested.keys) AS desired(key)
                LEFT JOIN knowledge.enrichment_request AS request
                    ON (request.kind, request.request_key) = ('jorf', desired.key)
                LEFT JOIN ingestion.document AS captured
                    ON (captured.source, captured.id) = ('jorf', request.input_revision)
                    AND captured.external_id = desired.key AND captured.version = @CaptureVersion
                LEFT JOIN LATERAL (
                    SELECT CASE WHEN attempt.payload_redacted_at IS NULL THEN attempt.id END AS attempt_id
                    FROM knowledge.document_analysis_binding AS binding
                    JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                    WHERE (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                          (request.kind, request.request_key, request.input_revision, request.documentary_generation)
                      AND binding.withdrawn_at IS NULL AND attempt.status = 'response_received'
                      AND request.outcome = @Ready
                    ORDER BY binding.bound_at DESC LIMIT 1
                ) AS response ON captured.id IS NOT NULL
                CROSS JOIN LATERAL (SELECT CASE WHEN captured.id IS NULL THEN false ELSE
                    knowledge.document_analysis_withdrawn('jorf', NULL, captured.external_id,
                        @DocumentVersion, captured.sha256, NULL,
                        ARRAY(SELECT jsonb_array_elements_text(captured.analysis_input -> 'Aliases'))) END AS withdrawn) AS eligibility
            ), summary AS (
                SELECT CASE
                    WHEN EXISTS (SELECT FROM status WHERE CASE WHEN failed THEN attempt_id IS NULL AND NOT withdrawn ELSE false END)
                        THEN 'analysis-failed'
                    WHEN EXISTS (SELECT FROM status WHERE attempt_id IS NULL AND NOT withdrawn) THEN 'analysis-pending'
                    END AS outcome
            )
            """;

    private static async Task<Dictionary<string, ArticleStatus>> ReadArticleStatusAsync(NpgsqlConnection connection,
        string[] keys, CancellationToken token) =>
        (await connection.QueryAsync<ArticleStatus>(new CommandDefinition($"""
            WITH requested AS (SELECT @keys::text[] AS keys), {ArticleStatusSql}
            SELECT status.key, status.withdrawn, summary.outcome,
                captured.analysis_input::text AS "Payload", attempt.response_json AS "Response"
            FROM status CROSS JOIN summary
            LEFT JOIN ingestion.document AS captured ON summary.outcome IS NULL
                AND status.attempt_id IS NOT NULL AND captured.id = status.document_id
            LEFT JOIN knowledge.document_analysis_attempt AS attempt ON summary.outcome IS NULL
                AND attempt.id = status.attempt_id
            """, new { keys, CaptureVersion, DocumentVersion, Ready }, cancellationToken: token)))
            .ToDictionary(item => item.Key, StringComparer.Ordinal);

    private static IReadOnlyList<JorfFact> ReadMeasureFacts(JorfMeasureArticle snapshotArticle, ArticleStatus analysis)
    {
        var article = analysis.Payload is { } payload ? JsonSerializer.Deserialize<JorfMeasureArticle>(payload) : null;
        if (article?.Segments is null || (article.TextId, article.ArticleId, article.Path, article.Title, article.Kind) !=
            (snapshotArticle.TextId, snapshotArticle.ArticleId, snapshotArticle.Path, snapshotArticle.Title, snapshotArticle.Kind))
            throw new InvalidDataException("Article de l’archive d’analyse JORF incohérent.");
        var text = analysis.Response is { } json ? DocumentResponsesRun.ReadCompletedText(json) : null;
        return JorfConnector.ReadMeasureResponse(article with { CabinetSignature = snapshotArticle.CabinetSignature },
            text ?? throw new InvalidDataException("Réponse JORF incomplète."));
    }

    private async Task<string?> StageAsync(string selector, string filename, JorfSnapshot archive,
        CollectionLease? lease, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            await JsonSerializer.SerializeAsync(gzip, archive with
            {
                MeasureArticles = archive.MeasureArticles!.Select(article => article with { Segments = [] }).ToArray()
            }, cancellationToken: token);
        var document = archive.Document;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, token);
        if (archive.StockArticleBaseId is not null &&
            await SnapshotStore.ValidateJorfStockArticlesAsync(
                JorfObservations.BuildSnapshot(archive, token), connection, transaction, token) is { } invalid)
        {
            return invalid;
        }
        var archiveVersion = JorfObservations.DocumentVersion(archive);
        var aliases = await connection.QuerySingleAsync<string[]>(new CommandDefinition("""
            SELECT ingestion.document_withdrawal_keys('jorf', @ExternalId, @Version, @Sha256)
            """, new
        {
            document.ExternalId,
            document.Sha256,
            Version = archiveVersion
        }, transaction, cancellationToken: token));
        var dates = archive.Acts.ToDictionary(act => act.JorfText, act => act.PublishedAt, StringComparer.Ordinal);
        var articles = archive.MeasureArticles!;
        var keys = articles.Select(article => InputKey(archive, article)).ToArray();
        var (sha, sameKeys) = await connection.QuerySingleAsync<(string, bool)>(new CommandDefinition("""
            INSERT INTO ingestion.jorf_analysis_archive AS old (selector, filename, sha256, snapshot, article_keys)
            VALUES (@selector, @filename, @Sha256, @snapshot, @keys)
            ON CONFLICT (selector, filename) DO UPDATE SET sha256 = old.sha256
            RETURNING sha256, article_keys IS NOT DISTINCT FROM @keys
            """, new { selector, filename, document.Sha256, snapshot = buffer.ToArray(), keys }, transaction, cancellationToken: token));
        if (sha != document.Sha256)
            throw new InvalidDataException("L’archive JORF a changé pendant sa préparation.");
        if (!sameKeys)
            return "analysis-pending";
        var collectedAt = DateTimeOffset.Parse(document.CollectedAt, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var group in articles.Chunk(ArticleBatchSize))
        {
            var payloads = group.Select(article => JsonSerializer.Serialize(new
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
                ArchiveVersion = archiveVersion,
                Aliases = aliases.Concat([article.TextId, article.ArticleId]).Distinct().ToArray()
            })).ToArray();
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
                ON CONFLICT (kind, request_key) DO NOTHING
                """, new
            {
                CaptureVersion,
                document.Producer,
                document.License,
                collectedAt,
                priority = archive.Stock is null ? 10 : 0,
                keys = group.Select(article => InputKey(archive, article)).ToArray(),
                titles = group.Select(article => article.Title).ToArray(),
                urls = group.Select(article => $"https://www.legifrance.gouv.fr/jorf/article_jo/{article.ArticleId}").ToArray(),
                payloads,
                hashes = payloads.Select(payload => SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToArray()
            }, transaction, cancellationToken: token));
        }
        if (archive.Stock is null)
            await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.collection_jorf_daily_issue (archive, edition_order, outcome)
            VALUES (@filename, @EditionOrder, 'announced')
            ON CONFLICT (archive) DO NOTHING
            """, new { filename, archive.EditionOrder }, transaction, cancellationToken: token));
        if (lease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
        await transaction.CommitAsync(token);
        return null;
    }

    private static Task LockSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES ('jorf') ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = 'jorf' FOR NO KEY UPDATE;
            """, transaction: transaction, cancellationToken: token));

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        await using var connection = dataSource.CreateConnection();
        var captured = await connection.QuerySingleOrDefaultAsync<Captured>(new CommandDefinition("""
            SELECT captured.url, captured.sha256, captured.analysis_input::text AS "Payload",
                request.documentary_input AS "Fingerprint",
                split_part(captured.analysis_input ->> 'ArchiveVersion', ':', 2)::integer AS "ExtractionVersion",
                split_part(captured.analysis_input ->> 'ArchiveVersion', ':', 3) = 'stock' AS "Stock",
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
        var institutional = JorfConnector.IsInstitutionalMeasure(article.Kind);
        var primeMinisterCabinet = article.Kind == JorfConnector.PrimeMinisterCabinetMeasureKind;
        var government = article.Kind == JorfConnector.GovernmentMeasureKind;
        var model = primeMinisterCabinet || government ? MobilityResponsesClient.TerraModel : MobilityResponsesClient.Model;
        var literalSecondment = article.Kind == JorfConnector.ContinuedSecondment
            && captured.ExtractionVersion >= JorfConnector.SecondmentAnalysisExtractionVersion;
        var clarifiedSignature = article.Kind == JorfConnector.SignatureDelegation
            && captured.ExtractionVersion >= JorfConnector.SignatureAnalysisExtractionVersion;
        var explicitEndOfOffice = institutional &&
            captured.ExtractionVersion >= JorfConnector.InstitutionalDecisionAnalysisExtractionVersion;
        var request = PrepareRequest(article, literalSecondment, clarifiedSignature, explicitEndOfOffice);
        var batchProjectId = captured.Stock && clarifiedSignature && configuration.GetValue<bool>("Canonical:JorfResponses:BatchStock")
            ? access.ProjectId : null;
        var promptVersion = government ? "4" : primeMinisterCabinet ? "3" : institutional ? explicitEndOfOffice ? "2" : "1" :
            literalSecondment ? "5" : clarifiedSignature ? "3" : "2";
        var input = new DocumentAnalysisInput(request?.ComputeSha256() ?? captured.Sha256, model,
            institutional ? "jorf-institutional-v1" : "jorf-measure-v1", promptVersion, "1",
            null, default, captured.Url, captured.Sha256, DocumentVersion,
            MaySubmit: (access.Region is "Europe" or "Global")
                && access.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) == true
                && !string.IsNullOrEmpty(access.ApiKey),
            InputDocumentId: claim.InputRevision, DocumentAliases: captured.Aliases.Cast<string>().ToArray(),
            DocumentaryInput: captured.Fingerprint, BatchProjectId: batchProjectId);
        return await run.ReadAsync(claim, input,
            (_, _, _) => Task.FromResult(batchProjectId is not null && request is not null ? responses.ForBatch(request) : request),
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

    internal OpenAiRequest? PrepareRequest(JorfMeasureArticle article, bool literalSecondment = false, bool clarifiedSignature = false,
        bool explicitEndOfOffice = false)
    {
        var institutional = JorfConnector.IsInstitutionalMeasure(article.Kind);
        var primeMinisterCabinet = article.Kind == JorfConnector.PrimeMinisterCabinetMeasureKind;
        var government = article.Kind == JorfConnector.GovernmentMeasureKind;
        var model = primeMinisterCabinet || government ? MobilityResponsesClient.TerraModel : MobilityResponsesClient.Model;
        var instructions = government ? JorfConnector.GovernmentInstructions : primeMinisterCabinet ? JorfConnector.PrimeMinisterCabinetInstructions :
            institutional ? explicitEndOfOffice
            ? JorfConnector.InstitutionalDecisionInstructions : JorfConnector.InstitutionalInstructions :
            literalSecondment ? JorfConnector.ContinuedSecondmentInstructions :
            clarifiedSignature ? JorfConnector.SignatureDelegationInstructions : JorfConnector.MeasureInstructions;
        return (literalSecondment || primeMinisterCabinet || government ? null : Prepare(null)) ?? Prepare(CompactJson);

        OpenAiRequest? Prepare(JsonSerializerOptions? options) => responses.PrepareDocument(instructions,
            JorfConnector.BuildMeasureInput(article, options), institutional ? "jorf_institutional" : "jorf_decisions",
            institutional ? InstitutionalSchema : MeasureSchema, "Direction de l’information légale et administrative (DILA)",
            "Licence ouverte Etalab 2.0", options, model);
    }

    private static string InputKey(JorfSnapshot archive, JorfMeasureArticle article)
    {
        var key = $"{article.ArticleId}:{archive.Document.Sha256}";
        return archive.AnalysisVersion is null ? key : $"{key}:{JorfObservations.DocumentVersion(archive)}";
    }

    private sealed record Captured(string Url, string Sha256, string Payload, byte[] Fingerprint, int? ExtractionVersion,
        bool Stock, Array Aliases);
    private sealed record StagedSelection(string Selector, string Filename);
    private sealed record Staged(string Sha256, string? Outcome);
    private sealed record StagedArchive(byte[] Snapshot, Array? ArticleKeys);
    private sealed record ArticleStatus(string Key, bool Withdrawn, string? Outcome, string? Payload, string? Response);
}
