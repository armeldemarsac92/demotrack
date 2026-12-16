using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class JorfStock(NpgsqlDataSource dataSource, JorfConnector connector, JorfCatalogueReader catalogue,
    IConfiguration? configuration = null, DocumentExtraction? extraction = null)
{
    internal const int MappingRevision = 36;
    private const int CatchUpLimit = 3;
    private const int DailyRefreshLimit = 96;
    internal static readonly string MappingVersion = $"rules:{MappingRevision}:stock";
    internal static readonly string DailyVersion = $"rules:{MappingRevision}:daily";

    internal static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue("Sync:Sources:jorf", true) || configuration.GetValue<bool>("Sync:Sources:jorf-history");

    private sealed record Stock(Guid Id, long Revision, string Filename, DateTime Edition, DateTime CheckedAt,
        bool Current, bool Withdrawn);

    private async Task<Stock?> LastStockAsync(bool recent, CancellationToken token)
    {
        await using var db = dataSource.CreateConnection();
        return await db.QuerySingleOrDefaultAsync<Stock>(new CommandDefinition($"""
            SELECT latest.id, latest.revision, d.external_id AS Filename, latest.edition_order AS Edition,
                   latest.checked_at AS CheckedAt, starts_with(d.version, @MappingVersion) AS Current,
                   EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id) AS Withdrawn
            {LatestStock(recent)}
            """, new { MappingVersion, JorfConnector.RecentPublicationDays }, cancellationToken: token));
    }

    internal async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(
        IConfiguration configuration, DateTimeOffset now, CancellationToken token)
    {
        var daily = configuration.GetValue("Sync:Sources:jorf", true);
        var history = configuration.GetValue<bool?>("Sync:Sources:jorf-history");
        var historyDays = configuration.GetValue<int?>("Sync:CadenceDays:jorf-history");
        var interval = TimeSpan.FromDays(Math.Max(1, configuration.GetValue("Sync:CadenceDays:jorf", 1)));
        if (!daily && history != true)
            return (interval, null);

        var split = history.HasValue || historyDays.HasValue;
        var recent = history == false;
        var last = await LastStockAsync(recent, token);
        var bootstrap = split && !recent && last is not { Withdrawn: false } &&
            await LastStockAsync(true, token) is not { Withdrawn: false };
        if (bootstrap && !daily)
            return (interval, null);

        var stockInterval = split && !recent ? TimeSpan.FromDays(Math.Max(1, historyDays ?? 7)) : interval;
        var confirmed = last is { Current: true, Withdrawn: false } ? last.CheckedAt : DateTime.MinValue;
        var stockDelay = stockInterval - (now.UtcDateTime - confirmed);
        var dailyDelay = TimeSpan.MaxValue;
        var deferred = false;
        if (daily)
        {
            await using var db = dataSource.CreateConnection();
            var (checkedAt, failedAt, pending) = await db.QuerySingleAsync<(DateTime?, DateTime?, bool)>(new CommandDefinition("""
                SELECT catalogue_checked_at, stock_failed_at,
                       EXISTS (SELECT FROM ingestion.pending_jorf_daily_issues(@MappingRevision) WHERE first_check)
                FROM ingestion.source WHERE key = 'jorf'
                """, new { MappingRevision }, cancellationToken: token));
            if (!bootstrap && failedAt > confirmed)
            {
                stockDelay = stockInterval - (now.UtcDateTime - failedAt.Value);
                deferred = stockDelay > TimeSpan.Zero;
            }
            dailyDelay = pending ? TimeSpan.Zero :
                interval - (now.UtcDateTime - (checkedAt > confirmed ? checkedAt.Value : confirmed));
        }
        if (stockDelay > TimeSpan.Zero && dailyDelay > TimeSpan.Zero)
            return (stockDelay < dailyDelay ? stockDelay : dailyDelay, null);

        var checkStock = stockDelay <= TimeSpan.Zero;
        // The separate daily/history schedule keeps the larger daily pass.
        var limit = split ? DailyRefreshLimit : CatchUpLimit;
        var (result, more) = await RefreshAsync(last, recent || bootstrap, checkStock, daily ? limit : 0, now, deferred, token);
        if (bootstrap && result.BatchId is not null)
            return (TimeSpan.Zero, result.Outcome);
        if (more)
            return (TimeSpan.FromSeconds(15), result.Outcome);
        if (checkStock)
            stockDelay = stockInterval;
        if (daily)
            dailyDelay = interval;
        return (stockDelay < dailyDelay ? stockDelay : dailyDelay, result.Outcome);
    }

    private async Task<(SnapshotResult Result, bool More)> RefreshAsync(Stock? last, bool recent, bool checkStock,
        int dailyLimit, DateTimeOffset? now, bool incomplete, CancellationToken token)
    {
        var listing = await catalogue.ReadAsync(token);
        // A recent stock is enough to process daily notices while the first full stock is unavailable.
        var available = last ?? (dailyLimit > 0 && !recent ? await LastStockAsync(true, token) : null);
        if (dailyLimit > 0)
            await RememberAsync(listing.DailyArchives, available is { Withdrawn: false } ? available.Edition : null, token);
        if (!JorfConnector.TryStockEditionOrder(listing.LatestStock, out var edition) || available?.Edition > edition)
            throw new InvalidDataException("Le catalogue du JORF est antérieur au stock accepté.");

        var result = available is { Withdrawn: false } ? new SnapshotResult(available.Id, available.Revision, "unchanged", 0) : null;
        if (checkStock && (last?.Filename != listing.LatestStock || last is { Current: false, Withdrawn: false }))
        {
            try
            {
                var stock = await ImportSnapshotAsync(await connector.ReadStockAsync(listing.LatestStock, recent, token, Requested()), token);
                if (stock.Outcome is "accepted" or "unchanged" || result is null || dailyLimit == 0)
                    result = stock;
                else
                    incomplete = true;
            }
            catch (Exception error) when (dailyLimit > 0 && result is not null && ArchiveError(error, token))
            {
                // A failed stock update must not hold back corrections to the last accepted edition.
                incomplete = true;
            }
        }
        if (result is null || result.Outcome is not ("accepted" or "unchanged"))
            return (result ?? new(null, last?.Revision ?? 0, "withdrawn", 0), false);

        await using var db = dataSource.CreateConnection();
        if (now.HasValue && checkStock && incomplete)
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.source SET stock_failed_at = greatest(stock_failed_at, @now) WHERE key = 'jorf'
                """, new { now }, cancellationToken: token));
        if (now.HasValue && checkStock && !incomplete && result.Outcome == "unchanged")
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.batch SET last_confirmed_at = @now
                WHERE id = @BatchId AND (last_confirmed_at IS NULL OR last_confirmed_at < @now)
                """, new { result.BatchId, now }, cancellationToken: token));
        if (configuration is not null && extraction is not null && Requested() is { } articles &&
            await JorfReading.ResumeAsync(dataSource, configuration, extraction, articles, token) is { } resumed)
            result = resumed;
        if (dailyLimit == 0)
            return (result, false);

        var pending = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT archive FROM ingestion.pending_jorf_daily_issues(@MappingRevision)
            WHERE first_check OR archive = ANY(@DailyArchives)
            ORDER BY first_check DESC, CASE WHEN NOT first_check THEN last_checked_at END, edition_order
            LIMIT @dailyLimit
            """, new { MappingRevision, listing.DailyArchives, dailyLimit }, cancellationToken: token))).AsList();
        var accepted = result.Outcome == "accepted";
        foreach (var archive in pending)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var daily = await ImportArchiveAsync(archive, token);
                accepted |= daily.Outcome == "accepted";
                if (daily.BatchId is not null && daily.Revision > result.Revision)
                    result = daily;
            }
            catch (Exception error) when (ArchiveError(error, token))
            {
                await RecordIssueAsync(archive, error is HttpRequestException or HttpIOException or OperationCanceledException
                    ? "archive-unavailable" : "invalid-edition", token);
            }
        }

        var (more, unresolved, id, revision) = await db.QuerySingleAsync<(bool, bool, Guid?, long?)>(new CommandDefinition("""
            SELECT open.more, open.unresolved, latest.id, latest.revision
            FROM (
                SELECT coalesce(bool_or(first_check), false) AS more, count(*) > 0 AS unresolved
                FROM ingestion.pending_jorf_daily_issues(@MappingRevision)
            ) open
            LEFT JOIN (
                SELECT b.id, b.revision
                FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                WHERE b.source = 'jorf' AND b.revision > @Revision AND split_part(d.version, ':', 3) = 'daily'
                ORDER BY b.revision DESC LIMIT 1
            ) latest ON true
            """, new { MappingRevision, result.Revision }, cancellationToken: token));
        if (revision.HasValue)
            result = result with { BatchId = id, Revision = revision.Value };
        if (more && !incomplete)
            return (result with { Outcome = "catch-up" }, true);
        if (now.HasValue && !more)
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.source SET catalogue_checked_at = greatest(catalogue_checked_at, @now) WHERE key = 'jorf'
                """, new { now }, cancellationToken: token));
        if (incomplete || unresolved)
            return (result with { Outcome = accepted ? "partial" : "invalid-edition" }, more);
        return (result with { Outcome = accepted ? "accepted" : "unchanged" }, false);
    }

    private static bool ArchiveError(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is InvalidDataException or System.Xml.XmlException or EndOfStreamException
            or HttpRequestException or HttpIOException or OperationCanceledException;

    private async Task RememberAsync(string[] files, DateTime? boundary, CancellationToken token)
    {
        var listed = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var file in files)
            if (JorfConnector.TryDailyEditionOrder(file, out var order) && (boundary is null || order >= boundary))
                listed[file] = order;

        // Commit the listing before reading any archive. Preserve replays of
        // earlier mappings even when the file has fallen out of the catalogue.
        await using var db = dataSource.CreateConnection();
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.collection_jorf_daily_issue(archive, edition_order, outcome)
            SELECT archive, edition, 'announced' FROM unnest(@files::text[], @orders::timestamp[]) AS listed(archive, edition)
            UNION ALL
            SELECT d.external_id, b.edition_order, 'announced'
            FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
            WHERE b.source = 'jorf' AND b.edition_order >= coalesce(@boundary::timestamp, '-infinity')
              AND ingestion.jorf_daily_reader(d.version) < @MappingRevision
            ON CONFLICT (archive) DO NOTHING
            """, new { files = listed.Keys.ToArray(), orders = listed.Values.ToArray(), boundary, MappingRevision },
            cancellationToken: token));
    }

    private async Task RecordIssueAsync(string archive, string outcome, CancellationToken token)
    {
        await using var db = dataSource.CreateConnection();
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.collection_jorf_daily_issue
            SET outcome = @outcome, last_checked_at = clock_timestamp(), last_checked_mapping_revision = @MappingRevision
            WHERE archive = @archive AND outcome NOT IN ('withdrawn', 'covered-by-stock')
            """, new { archive, outcome, MappingRevision }, cancellationToken: token));
    }

    private async Task<SnapshotResult> ImportArchiveAsync(string selector, CancellationToken token)
    {
        var result = await ImportSnapshotAsync(await connector.ReadAsync(selector, token, Requested()), token);
        if (result.Outcome is ("withdrawn" or "superseded") && JorfConnector.TryDailyEditionOrder(selector, out _))
            await RecordIssueAsync(selector, result.Outcome == "withdrawn" ? "withdrawn" : "covered-by-stock", token);
        return result;
    }

    // An edition accepted before the journal may already be visible. Publish
    // its original receipt, never a new revision or a reconstructed snapshot.
    internal static readonly JournalSource Journal = new(JorfConnector.Source, """
        b.rejected = 0 AND EXISTS (
            SELECT FROM ingestion.overlapping_edition e
            CROSS JOIN LATERAL (SELECT split_part(d.version, ':', 3) AS kind) AS archive
            WHERE e.id = b.id
              AND d.url = @ExportBaseUrl || d.external_id AND d.published_on = b.edition_order::date
              AND (d.version ~ '^rules:[0-9]{1,9}:(stock(:.*)?|daily-removals)$'
                   OR ingestion.jorf_daily_reader(d.version) IS NOT NULL)
              AND d.external_id = CASE archive.kind WHEN 'stock' THEN 'Freemium_jorf_global_' ELSE 'JORF_' END
                  || to_char(b.edition_order, 'YYYYMMDD-HH24MISS') || '.tar.gz'
              AND CASE WHEN e.replayable THEN EXISTS (
                  SELECT FROM ingestion.source_scope s
                  WHERE (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision)
                    AND s.scope = CASE archive.kind
                        WHEN 'stock' THEN 'stock:' || d.sha256 WHEN 'daily' THEN 'daily:' || d.external_id END
                        || ':' || d.version
              ) ELSE EXISTS (
                  -- Unscoped archives shared a single projection. Only acknowledge
                  -- what that projection already covers, never publish its last patch alone.
                  SELECT FROM knowledge.source_projection p WHERE p.source = b.source AND p.revision >= b.revision
                    AND CASE WHEN archive.kind = 'stock' THEN b.publication_mode IN ('snapshot', 'stock_articles')
                             ELSE b.publication_mode = 'incremental' END
              ) END
              AND CASE WHEN archive.kind = 'daily-removals' THEN
                  b.received = 0 AND EXISTS (SELECT FROM ingestion.jorf_removed_nominal_object WHERE batch_id = b.id)
              WHEN b.received > 0 THEN EXISTS (
                  SELECT FROM ingestion.batch_coverage c
                  -- Historical counts preceded deduplication.
                  WHERE c.batch_id = b.id AND c.observed BETWEEN 1 AND b.received
                    AND (NOT e.replayable OR c.observed = b.received)
                    AND c.kind = CASE WHEN e.replayable AND archive.kind = 'daily'
                        THEN 'changed_document' ELSE 'nominal_decision' END
              ) ELSE NOT e.replayable AND (
                  EXISTS (SELECT FROM ingestion.nominal_article_scope WHERE batch_id = b.id)
                  OR EXISTS (SELECT FROM ingestion.nominal_text_scope WHERE batch_id = b.id)
                  OR EXISTS (SELECT FROM ingestion.jorf_removed_nominal_object WHERE batch_id = b.id)
                  -- Only the old schema attests a complete structure with no named objects.
                  OR (archive.kind = 'daily' AND to_jsonb(b) @> '{"nominal_text_scope_complete": true}'))
              END
        )
        """, new { JorfConnector.ExportBaseUrl });

    public async Task<SnapshotResult> ImportAsync(string? selector, CancellationToken token)
    {
        if (selector is null or "auto")
            return (await RefreshAsync(await LastStockAsync(false, token), recent: false, checkStock: true,
                dailyLimit: selector == "auto" ? CatchUpLimit : 0, now: null, incomplete: false, token)).Result;

        if (JorfConnector.ReadStockArticleSelection(selector) is { } articles)
        {
            (Guid Id, string Filename) stock;
            await using (var db = await dataSource.OpenConnectionAsync(token))
                stock = await db.QuerySingleOrDefaultAsync<(Guid, string)>(new CommandDefinition(
                    "SELECT latest.id, d.external_id " + PublishedStock, cancellationToken: token));
            if (stock.Filename is null)
                throw new InvalidDataException("Aucun stock intégral publié pour relire ces articles.");
            var snapshot = await connector.ReadStockAsync(stock.Filename, recent: false, token, Requested(articles));
            return await ImportSnapshotAsync(snapshot, token, (stock.Id, articles));
        }
        return await ImportArchiveAsync(selector, token);
    }

    internal const string Authorizations = "Canonical:JorfReading:Authorizations";

    private HashSet<string>? Requested(string[]? selected = null)
    {
        if (extraction is null || configuration is null)
            return null;
        var ids = configuration.GetSection(Authorizations).GetChildren()
            .Select(item => item["Id"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (selected is not null)
            ids.IntersectWith(selected);
        return ids.Count > 0 ? ids : null;
    }

    internal async Task<SnapshotResult> ImportSnapshotAsync(JorfSnapshot snapshot, CancellationToken token,
        (Guid BaseId, string[] Articles)? selection = null)
    {
        if (configuration is null || extraction is null || !snapshot.Acts.Any(a => a.Readings is { Count: > 0 }))
            return await AcceptAsync(dataSource, snapshot, token, selection);

        // A selection may consist entirely of new facts. Its evidence is the pinned,
        // published stock. For a new edition, commit native facts and corrections first.
        var native = selection is null ? await AcceptAsync(dataSource, snapshot, token) : null;
        if (native is not null && native is not { Outcome: "accepted" or "unchanged", BatchId: not null })
            return native;

        var id = selection?.BaseId ?? native!.BatchId!.Value;
        List<JorfReading.Input> prepared = [];
        foreach (var act in snapshot.Acts)
        {
            foreach (var article in act.Readings ?? [])
            {
                if (selection is { } pick && !pick.Articles.Contains(article.ArticleId))
                    continue;
                if (await JorfReading.PrepareAsync(dataSource, configuration, extraction, snapshot, id, act, article,
                    selection is not null, token) is { } input)
                    prepared.Add(input);
            }
        }
        if (selection is not null)
            return await AcceptAsync(dataSource, snapshot, token, selection, prepared.Count == 0 ? null : prepared);
        if (prepared.Count == 0)
            return native!;

        var result = await AcceptAsync(dataSource, snapshot with { Acts = [] }, token, prepared: prepared);
        return result.Outcome == "accepted" ? result : native!;
    }

    private static string LatestStock(bool recent) => $"""
        FROM (
            SELECT b.id, b.document_id, b.source, b.revision, b.edition_order,
                   greatest(b.accepted_at, b.last_confirmed_at) AS checked_at
            FROM ingestion.batch b JOIN ingestion.document edition ON edition.id = b.document_id
            WHERE b.source = 'jorf' AND b.coverage_end = edition.published_on
              AND {(recent ? "b.coverage_start <= edition.published_on - @RecentPublicationDays" : "b.coverage_start = DATE '1990-01-01'")}
            ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
        ) latest
        JOIN ingestion.document d ON d.id = latest.document_id
        """;

    internal static readonly string PublishedStock = LatestStock(false) + "\n" + """
        JOIN read_model.directory_current_revision live ON (live.source, live.revision) = (latest.source, latest.revision)
        WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
        """;

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, JorfSnapshot snapshot,
        CancellationToken token, (Guid BaseId, string[] Articles)? selection = null,
        List<JorfReading.Input>? prepared = null)
    {
        var document = snapshot.Document;
        var window = snapshot.Stock;
        DateTime edition;
        if (window is null)
        {
            if (selection is not null || !JorfConnector.TryDailyEditionOrder(document.ExternalId, out edition))
                throw new InvalidDataException("Le nom de l’édition quotidienne JORF est invalide.");
        }
        else if (snapshot.Texts <= 0 || snapshot.Articles <= 0 ||
            !JorfConnector.TryStockEditionOrder(document.ExternalId, out edition) ||
            window.End > DateOnly.FromDateTime(edition) || window.Start > window.End)
            throw new InvalidDataException("Le stock JORF est incomplet ou sa période est invalide.");

        var version = window is null ? DailyVersion : MappingVersion + window.Selector["stock".Length..];
        var publication = DateOnly.FromDateTime(edition);
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);

        var readings = prepared is null || selection is not null
            ? await JorfReading.ReadAsync(db, tx, snapshot, edition, selection?.Articles, token)
            : [];
        if (prepared is not null)
        {
            if (selection is null)
            {
                var coverage = await JorfReading.CoveringStocksAsync(db, tx, prepared[0].BatchId,
                    prepared.Select(i => i.Approval.DocumentId).ToArray(), token);
                var pending = coverage.Where(c => c.Pending).Select(c => c.Id).ToHashSet();
                if (pending.Count > 0)
                {
                    await DocumentAdmission.FinishAsync(db, tx, [.. pending], "projection-pending", token);
                    prepared = prepared.Where(i => !pending.Contains(i.Approval.DocumentId)).ToList();
                    if (prepared.Count == 0)
                    {
                        await tx.CommitAsync(token);
                        return new(null, revision, "projection-pending", 0);
                    }
                }
            }
            foreach (var (key, reading) in await JorfReading.VerifiedAsync(db, tx, prepared, token))
                readings.TryAdd(key, reading);
            if (selection is null && readings.Count == 0)
            {
                await DocumentAdmission.FinishAsync(db, tx, prepared.Where(i => i.Permitted())
                    .Select(i => i.Approval.DocumentId).ToArray(), "unverified", token);
                await tx.CommitAsync(token);
                return new(null, revision, "unverified", 0);
            }
        }
        var selected = selection?.Articles.ToHashSet(StringComparer.Ordinal);
        var (observations, proofs) = Decisions(snapshot, selected, readings, token);
        var decisions = observations.OfType<NominalDecisionObservation>();
        var received = decisions.Count();
        if (window is not null && received == 0)
            throw new InvalidDataException("Aucune mesure nominative vérifiable dans le stock.");

        JorfChanges? changes = null;
        if (window is null)
        {
            changes = await JorfChanges.ReadAsync(db, tx, snapshot, decisions, edition, token,
                prepared?.Select(i => i.Article).ToArray());
            if (changes is null)
                return new(null, revision, "superseded", 0);
            if (prepared is null && changes.Articles.Count != snapshot.ReplacedArticles?.Count && received > 0)
            {
                var retained = changes.Articles.Select(a => a.ArticleId).ToHashSet(StringComparer.Ordinal);
                var covered = decisions.Where(d => !retained.Contains(d.ArticleId)).Select(d => d.Evidence.ExternalId).ToHashSet();
                foreach (var key in readings.Keys.Where(id => !retained.Contains(readings[id].Fact.ArticleId)).ToArray())
                    readings.Remove(key);
                observations.RemoveAll(o => covered.Contains(o.Evidence.SourceRecordId!));
                proofs.RemoveAll(p => covered.Contains(p.ExternalId));
            }
        }
        else if (selection is { } pick)
        {
            if (window.Start != new DateOnly(1990, 1, 1) || window.End != publication ||
                !selected!.SetEquals(decisions.Select(o => o.ArticleId)))
                throw new InvalidDataException("La sélection ne correspond pas au stock intégral.");

            var keys = string.Join('\n', selected!.Order(StringComparer.Ordinal));
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keys)));
            // Keep a pre-upgrade receipt only if it was accepted on this same stock.
            version = await db.QuerySingleOrDefaultAsync<string>(Command($"""
                SELECT CASE WHEN EXISTS (
                    SELECT FROM ingestion.source_scope s WHERE s.source = 'jorf'
                      AND s.scope = 'stock:' || d.sha256 || ':' || @legacy AND s.revision > latest.revision
                ) THEN @legacy ELSE @pinned END
                {PublishedStock}
                  AND (latest.id, d.external_id, d.sha256, d.url, latest.edition_order)
                    = (@BaseId, @ExternalId, @Sha256, @Url, @edition)
                """, new
            {
                pick.BaseId,
                document.ExternalId,
                document.Sha256,
                document.Url,
                edition,
                legacy = $"{version}:articles:{digest}",
                pinned = $"{version}:articles:{pick.BaseId:D}:{digest}"
            })) ?? throw new InvalidDataException("Le stock intégral publié a changé depuis la sélection des articles.");
        }
        else
        {
            if (await db.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (
                    SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.source = 'jorf' AND b.edition_order = @edition AND split_part(d.version, ':', 3) = 'stock'
                      AND d.sha256 <> @Sha256
                )
                """, new { edition, document.Sha256 })))
                throw new InvalidDataException("L’empreinte du stock JORF a changé à date d’édition égale.");

            var latest = await db.QuerySingleOrDefaultAsync<(DateTime? Edition, string Hash, int Count)>(Command("""
                SELECT b.edition_order, d.sha256, b.received
                FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                WHERE b.source = 'jorf' AND b.coverage_start = @Start
                  AND (b.coverage_end = @End OR (@Full AND b.coverage_end = d.published_on))
                ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
                """, new { Start = window.Start.ToDateTime(TimeOnly.MinValue), End = window.End.ToDateTime(TimeOnly.MinValue), Full = window.Start == new DateOnly(1990, 1, 1) && window.End == publication }));
            if (prepared is null && latest.Edition > edition)
                return new(null, revision, "superseded", 0);
            if (prepared is null && latest.Count * 0.8 > received && latest.Hash != document.Sha256)
                throw new InvalidDataException("La couverture du stock JORF est anormalement réduite.");
        }

        if (prepared is not null && window is not null && selected is null)
            version += $":articles:{prepared[0].BatchId:D}";
        if (readings.Count > 0)
        {
            var supports = string.Join('\n', readings.OrderBy(r => r.Key, StringComparer.Ordinal)
                .Select(r => $"{r.Key}:{r.Value.Binding:D}"));
            version += ":readings:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(supports)));
        }

        var input = new ObservationDocument(document.ExternalId, version, document.Producer, document.Title,
            document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
            publication, document.Sha256, snapshot.ProviderUpdatedAt)
        {
            WithdrawalAliases = [snapshot.ArchiveKey, $"{snapshot.ArchiveKey}:rules:{MappingRevision}"]
        };

        // Separate archive and selection receipts. An omitted fact is not a withdrawal.
        var scope = changes is null ? "stock:" + document.Sha256 + ":" + version :
            "daily:" + document.ExternalId + ":" + version;
        var documents = changes?.DocumentKeys();
        // A validated structure alone proves receipt of the archive, never replacement of a decision.
        if (documents is { Count: 0 } && (snapshot.Texts > 0 || snapshot.Articles > 0))
            documents.Add(document.ExternalId);
        var editionSnapshot = new ObservationSnapshot(JorfConnector.Source, input, observations, documents?.Count ?? received, 0,
            new Dictionary<string, int> { [changes is null ? "nominal_decision" : "changed_document"] = 1 })
        { Overlapping = true, AssignmentProofs = proofs, ChangedDocuments = documents };
        var result = await SnapshotStore.AcceptAsync(db, tx, editionSnapshot, scope, null, token);
        async Task<bool> SelectionWithdrawnAsync() =>
            selected is not null && await db.ExecuteScalarAsync<int>(Command("""
                SELECT count(DISTINCT d.article_id) FROM ingestion.nominal_decision_observation d
                JOIN ingestion.public_observation proof ON proof.id = d.observation_id
                WHERE d.batch_id = @BatchId
                """, new { result.BatchId })) != selected.Count;

        if (result.Outcome == "unchanged" && await SelectionWithdrawnAsync())
            return new(null, revision, "withdrawn", 0);
        if (result.Outcome != "accepted")
            return result;
        if (changes is null && result.Observations == 0)
            return new(null, revision, "withdrawn", 0);

        await db.ExecuteAsync(Command("""
            UPDATE ingestion.batch SET edition_order = @edition,
                coverage_start = @start, coverage_end = @end
            WHERE id = @BatchId;
            SELECT ingestion.link_jorf_withdrawals(@BatchId, NULL)
            """, new
        {
            result.BatchId,
            edition,
            start = selected is null && prepared is null ? window?.Start.ToDateTime(TimeOnly.MinValue) : null,
            end = selected is null && prepared is null ? window?.End.ToDateTime(TimeOnly.MinValue) : null
        }));

        if (readings.Count > 0)
        {
            await db.ExecuteAsync(Command("""
                UPDATE ingestion.nominal_decision_observation n SET analysis_binding_id = r.binding
                FROM unnest(@keys, @bindings) r(key, binding)
                JOIN ingestion.observation o ON o.external_id = r.key AND o.batch_id = @BatchId
                WHERE n.observation_id = o.id
                """, new
            {
                result.BatchId,
                keys = readings.Keys.Select(id => "jorf:decision:" + id).ToArray(),
                bindings = readings.Values.Select(r => r.Binding).ToArray()
            }));
        }
        if (changes is not null && prepared is null)
            await changes.SaveAsync(db, tx, result.BatchId!.Value, token);
        await db.ExecuteAsync(Command("SELECT ingestion.apply_jorf_changes(@BatchId)", new { result.BatchId }));

        if (await SelectionWithdrawnAsync())
            return new(null, revision, "withdrawn", 0);

        if (prepared is not null)
        {
            if (prepared.Any(i => !i.Permitted()))
                return new(null, revision, "superseded", 0);

            // Corrections apply in both arrival orders. A late reading earns a
            // receipt only for a claim that still has its public proof.
            var admitted = (await db.QueryAsync<long>(Command("""
                SELECT DISTINCT b.input_document_id
                FROM ingestion.nominal_decision_observation n
                JOIN ingestion.public_observation proof ON proof.id = n.observation_id
                JOIN knowledge.document_analysis_binding b ON b.binding_id = n.analysis_binding_id
                WHERE n.batch_id = @BatchId AND b.input_document_id IS NOT NULL
                """, new { result.BatchId }))).ToArray();
            if (selection is null && admitted.Length == 0)
                return new(null, revision, "superseded", 0);

            var receipt = ObservationBatchAccepted.Create(result.BatchId!.Value, JorfConnector.Source, result.Revision);
            await DocumentAdmission.FinishAsync(db, tx, admitted, "admitted", token, receipt.EventId);
            var other = prepared.Select(i => i.Approval.DocumentId).Except(admitted).ToArray();
            if (other.Length > 0)
                await DocumentAdmission.FinishAsync(db, tx, other, "unverified", token);
        }

        await tx.CommitAsync(token);
        return result;
    }

    private static (List<Observation>, List<AssignmentProof>) Decisions(JorfSnapshot snapshot, HashSet<string>? selected,
        Dictionary<string, JorfReading> readings, CancellationToken token)
    {
        var items = new List<Observation>();
        var proofs = new List<AssignmentProof>();
        var decisions = new Dictionary<string, (JorfAct Act, JorfFact Fact)>(StringComparer.Ordinal);
        static DateOnly? ReadDate(string? date) => date is null ? null :
            DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var local = readings.Count == 0 ? [] : snapshot.Acts.SelectMany(a => a.Facts)
            .Select(f => f.Id).Where(readings.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var additional = readings.Values.Where(r => !local.Contains(r.Fact.Id)).Select(r => r.Act).ToArray();
        foreach (var act in snapshot.Acts.Concat(additional))
        {
            var published = DateOnly.ParseExact(act.PublishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var original in act.Facts)
            {
                token.ThrowIfCancellationRequested();
                if (selected is not null && !selected.Contains(original.ArticleId))
                    continue;

                var fact = original;
                if (readings.TryGetValue(original.Id, out var reading) && local.Contains(original.Id))
                {
                    if (original.ExtractedRoleTitle is null && reading.Fact.ExtractedRoleTitle is { } recoveredRole &&
                        original.PersonName == reading.Fact.PersonName && original.ArticleId == reading.Fact.ArticleId &&
                        original.Excerpt == reading.Fact.Excerpt && original.ContextExcerpt == reading.Fact.ContextExcerpt &&
                        original.Locator == reading.Fact.Locator && original.ContextLocator == reading.Fact.ContextLocator &&
                        original.Kind == reading.Fact.Kind && act.JorfText == reading.Act.JorfText &&
                        act.Title == reading.Act.Title && act.PublishedAt == reading.Act.PublishedAt)
                        fact = original with { ExtractedRoleTitle = recoveredRole };
                    else
                    {
                        readings.Remove(original.Id);
                        reading = null;
                    }
                }

                var person = "jorf:person:" + fact.Id;
                var key = "jorf:decision:" + fact.Id;
                if (!decisions.TryAdd(key, (act, fact)))
                {
                    if (decisions[key] != (act, fact))
                        throw new InvalidDataException("La même décision JORF porte des preuves différentes.");
                    continue;
                }

                var evidence = new ObservationEvidence(key, fact.Locator, "official_decision", published,
                    [act.Url, "https://www.legifrance.gouv.fr/jorf/article_jo/" + fact.ArticleId],
                    SourceRecordId: key, WithdrawalAliases: [person], DocumentAliases: [act.JorfText, fact.ArticleId]);
                var cabinet = fact.Cabinet;
                items.Add(new PersonObservation(evidence with { ExternalId = person, WithdrawalAliases = null },
                    person, "", fact.PersonName));
                var effective = ReadDate(fact.EffectiveAt);
                if (OfficialAppointments.Measure(key, fact.PersonName, fact.Kind, fact.Excerpt, act.JorfText,
                    fact.ArticleId, effective) is { } proof)
                    proofs.Add(proof);
                items.Add(new NominalDecisionObservation(evidence, person, fact.Kind, act.JorfText, fact.ArticleId,
                    act.Title, fact.Excerpt, published, ReadDate(act.SignedAt), effective,
                    fact.ContextLocator, fact.ContextExcerpt, act.Nor, fact.ExtractedRoleTitle, fact.GovernmentRole,
                    cabinet is null ? (local.Contains(fact.Id) ? null : reading?.Issuer) : JsonSerializer.SerializeToElement(new
                    {
                        authorityLocator = cabinet.AuthorityLocator,
                        authorityExcerpt = cabinet.AuthorityExcerpt,
                        signatureLocator = cabinet.SignatureLocator,
                        signatureExcerpt = cabinet.SignatureExcerpt
                    })));
                if (cabinet is null || CabinetMandates.Appointment(cabinet) is not
                    [_, OrganizationObservation office, PositionObservation role])
                    continue;

                ObservationEvidence Linked(ObservationEvidence proof) => evidence with
                {
                    ExternalId = proof.ExternalId,
                    Locator = proof.Locator
                };
                items.Add(office with { Evidence = Linked(office.Evidence) });
                items.Add(role with { PersonKey = person, Evidence = Linked(role.Evidence), SourcePublishedOn = published });
            }
        }
        return (items, proofs);
    }
}
