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

internal sealed class JorfStock(NpgsqlDataSource dataSource, JorfConnector connector, JorfCatalogueReader catalogue)
{
    internal const int MappingRevision = 36;
    internal static readonly string MappingVersion = $"rules:{MappingRevision}:stock";
    internal static readonly string DailyVersion = $"rules:{MappingRevision}:daily";

    internal static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue("Sync:Sources:jorf", true) || configuration.GetValue<bool>("Sync:Sources:jorf-history");

    internal async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(
        IConfiguration configuration, DateTimeOffset now, CancellationToken token)
    {
        var daily = configuration.GetValue("Sync:Sources:jorf", true);
        var history = configuration.GetValue<bool?>("Sync:Sources:jorf-history");
        var historyDays = configuration.GetValue<int?>("Sync:CadenceDays:jorf-history");
        var interval = TimeSpan.FromDays(Math.Max(1, configuration.GetValue("Sync:CadenceDays:jorf", 1)));
        await using var db = dataSource.CreateConnection();

        // Default to the full stock. With history disabled, keep checking new
        // editions at the daily cadence but restrict each reading to the recent window.
        var recentOnly = history == false;
        if (!daily && history != true)
            return (interval, null);
        if (!recentOnly && (history.HasValue || historyDays.HasValue))
        {
            if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.source = 'jorf' AND b.coverage_end = d.published_on
                      AND b.coverage_start <= d.published_on - @RecentPublicationDays
                      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
                )
                """, new { JorfConnector.RecentPublicationDays }, cancellationToken: token)))
            {
                if (!daily)
                    return (interval, null);
                var recent = await ImportLatestAsync(recent: true, token);
                return (recent.Outcome == "accepted" ? TimeSpan.Zero : interval, recent.Outcome);
            }
            interval = TimeSpan.FromDays(Math.Max(1, historyDays ?? 7));
        }

        var last = await db.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition($"""
            SELECT latest.checked_at
            {LatestStock(recentOnly)}
            WHERE starts_with(d.version, @MappingVersion)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
            """, new { MappingVersion, JorfConnector.RecentPublicationDays }, cancellationToken: token));
        if (last.HasValue)
        {
            var remaining = interval - (now.UtcDateTime - last.Value);
            if (remaining > TimeSpan.Zero)
                return (remaining, null);
        }

        var result = await ImportLatestAsync(recentOnly, token);
        if (result.Outcome == "unchanged")
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.batch SET last_confirmed_at = @now
                WHERE id = @BatchId AND (last_confirmed_at IS NULL OR last_confirmed_at < @now)
                """, new { result.BatchId, now }, cancellationToken: token));
        return (interval, result.Outcome);
    }

    private async Task<SnapshotResult> ImportLatestAsync(bool recent, CancellationToken token)
    {
        var latest = (await catalogue.ReadAsync(token)).LatestStock;
        await using var db = dataSource.CreateConnection();
        var current = await db.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition($"""
            SELECT latest.id AS "BatchId", latest.revision AS "Revision",
                   CASE WHEN EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                        THEN 'withdrawn' ELSE 'unchanged' END AS "Outcome", 0 AS "Observations"
            {LatestStock(recent)}
            WHERE d.external_id = @latest AND starts_with(d.version, @MappingVersion)
            """, new { latest, MappingVersion, JorfConnector.RecentPublicationDays }, cancellationToken: token));
        return current ?? await AcceptAsync(dataSource, await connector.ReadStockAsync(latest, recent, token), token);
    }

    // An edition accepted before the journal may already be visible. Publish
    // its original receipt, never a new revision or a reconstructed snapshot.
    internal static async Task<int> RecoverJournalAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        const string source = JorfConnector.Source;
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT true FROM ingestion.source WHERE key = @source AND EXISTS (
                SELECT FROM ingestion.batch b WHERE b.source = @source
                  AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = b.id)
            ) FOR NO KEY UPDATE
            """, new { source }, tx, cancellationToken: token)))
            return 0;

        var missing = (await db.QueryAsync<(Guid Id, long Revision)>(new CommandDefinition("""
            SELECT b.id, b.revision
            FROM ingestion.overlapping_edition e
            JOIN ingestion.batch b ON b.id = e.id
            JOIN ingestion.document d ON d.id = b.document_id AND d.source = b.source
            CROSS JOIN LATERAL (SELECT split_part(d.version, ':', 3) AS kind) AS archive
            WHERE b.source = @source AND b.contract_version = @ContractVersion AND b.rejected = 0
              AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = b.id)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND d.url = @ExportBaseUrl || d.external_id AND d.published_on = b.edition_order::date
              AND d.version ~ '^rules:[0-9]{1,9}:(stock(:.*)?|daily|daily-removals)$'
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
            ORDER BY b.revision
            """, new { source, ObservationSnapshot.ContractVersion, JorfConnector.ExportBaseUrl }, tx, cancellationToken: token))).AsList();
        foreach (var (id, revision) in missing)
            await PostgreSqlOutbox.RecordAsync(db, tx, ObservationBatchAccepted.Create(id, source, revision), token);
        await tx.CommitAsync(token);
        return missing.Count;
    }
    public async Task<SnapshotResult> ImportAsync(string? selector, CancellationToken token)
    {
        await RecoverJournalAsync(dataSource, token);
        if (selector is null or "auto")
            return await ImportLatestAsync(recent: false, token);

        if (JorfConnector.ReadStockArticleSelection(selector) is { } articles)
        {
            string? filename;
            await using (var db = await dataSource.OpenConnectionAsync(token))
                filename = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                PublishedStock, cancellationToken: token));
            if (filename is null)
                throw new InvalidDataException("Aucun stock intégral publié pour relire ces articles.");
            return await AcceptAsync(dataSource, await connector.ReadStockAsync(filename, recent: false, token), token, articles);
        }
        return await AcceptAsync(dataSource, await connector.ReadAsync(selector, token), token);
    }

    private static string LatestStock(bool recent) => $"""
        FROM (
            SELECT b.id, b.document_id, b.source, b.revision,
                   greatest(b.accepted_at, b.last_confirmed_at) AS checked_at
            FROM ingestion.batch b JOIN ingestion.document edition ON edition.id = b.document_id
            WHERE b.source = 'jorf' AND b.coverage_end = edition.published_on
              AND {(recent ? "b.coverage_start <= edition.published_on - @RecentPublicationDays" : "b.coverage_start = DATE '1990-01-01'")}
            ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
        ) latest
        JOIN ingestion.document d ON d.id = latest.document_id
        """;

    private static readonly string PublishedStock = "SELECT d.external_id, d.sha256 " + LatestStock(false) + "\n" + """
        JOIN read_model.directory_current_revision live ON (live.source, live.revision) = (latest.source, latest.revision)
        WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
        """;

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, JorfSnapshot snapshot,
        CancellationToken token, string[]? articles = null)
    {
        var document = snapshot.Document;
        var window = snapshot.Stock;
        DateTime edition;
        if (window is null)
        {
            if (articles is not null || !JorfConnector.TryDailyEditionOrder(document.ExternalId, out edition))
                throw new InvalidDataException("Le nom de l’édition quotidienne JORF est invalide.");
        }
        else if (snapshot.Texts <= 0 || snapshot.Articles <= 0 ||
            !JorfConnector.TryStockEditionOrder(document.ExternalId, out edition) ||
            window.End > DateOnly.FromDateTime(edition) || window.Start > window.End)
            throw new InvalidDataException("Le stock JORF est incomplet ou sa période est invalide.");

        var selected = articles?.ToHashSet(StringComparer.Ordinal);
        var (observations, proofs) = Decisions(snapshot, selected, token);
        var decisions = observations.OfType<NominalDecisionObservation>();
        var received = decisions.Count();
        if (window is not null && received == 0)
            throw new InvalidDataException("Aucune mesure nominative vérifiable dans le stock.");

        var version = window is null ? DailyVersion : MappingVersion + window.Selector["stock".Length..];
        if (selected is not null)
        {
            var keys = string.Join('\n', selected.Order(StringComparer.Ordinal));
            version += ":articles:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keys)));
        }
        var input = new ObservationDocument(document.ExternalId, version, document.Producer, document.Title,
            document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
            DateOnly.FromDateTime(edition), document.Sha256, snapshot.ProviderUpdatedAt);

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);

        JorfChanges? changes = null;
        if (window is null)
        {
            changes = await JorfChanges.ReadAsync(db, tx, snapshot, decisions, edition, token);
            if (changes is null)
                return new(null, revision, "superseded", 0);
            if (changes.Articles.Count != snapshot.ReplacedArticles?.Count && received > 0)
            {
                var retained = changes.Articles.Select(a => a.ArticleId).ToHashSet(StringComparer.Ordinal);
                var covered = decisions.Where(d => !retained.Contains(d.ArticleId)).Select(d => d.Evidence.ExternalId).ToHashSet();
                observations.RemoveAll(o => covered.Contains(o.Evidence.SourceRecordId!));
                proofs.RemoveAll(p => covered.Contains(p.ExternalId));
            }
        }
        else if (selected is not null)
        {
            var stock = await db.QuerySingleOrDefaultAsync<(string Filename, string Hash)>(Command(
                PublishedStock, new { }));
            if (stock != (document.ExternalId, document.Sha256) || window.Start != new DateOnly(1990, 1, 1) ||
                window.End != input.PublishedOn ||
                !selected.SetEquals(decisions.Select(o => o.ArticleId)))
                throw new InvalidDataException("La sélection ne correspond pas au dernier stock intégral publié.");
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
                """, new { Start = window.Start.ToDateTime(TimeOnly.MinValue), End = window.End.ToDateTime(TimeOnly.MinValue), Full = window.Start == new DateOnly(1990, 1, 1) && window.End == input.PublishedOn }));
            if (latest.Edition > edition)
                return new(null, revision, "superseded", 0);
            if (latest.Count * 0.8 > received && latest.Hash != document.Sha256)
                throw new InvalidDataException("La couverture du stock JORF est anormalement réduite.");
        }

        // Separate archive and selection receipts. An omitted fact is not a withdrawal.
        var scope = changes is null ? "stock:" + document.Sha256 + ":" + version :
            "daily:" + document.ExternalId + ":" + version;
        var documents = changes?.DocumentKeys();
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
            start = selected is null ? window?.Start.ToDateTime(TimeOnly.MinValue) : null,
            end = selected is null ? window?.End.ToDateTime(TimeOnly.MinValue) : null
        }));

        if (changes is not null)
            await changes.SaveAsync(db, tx, result.BatchId!.Value, token);
        await db.ExecuteAsync(Command("SELECT ingestion.apply_jorf_changes(@BatchId)", new { result.BatchId }));

        if (await SelectionWithdrawnAsync())
            return new(null, revision, "withdrawn", 0);

        await tx.CommitAsync(token);
        return result;
    }

    private static (List<Observation>, List<AssignmentProof>) Decisions(JorfSnapshot snapshot, HashSet<string>? selected,
        CancellationToken token)
    {
        var items = new List<Observation>();
        var proofs = new List<AssignmentProof>();
        var decisions = new Dictionary<string, (JorfAct Act, JorfFact Fact)>(StringComparer.Ordinal);
        static DateOnly? ReadDate(string? date) => date is null ? null :
            DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var act in snapshot.Acts)
        {
            var published = DateOnly.ParseExact(act.PublishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var fact in act.Facts)
            {
                token.ThrowIfCancellationRequested();
                if (selected is not null && !selected.Contains(fact.ArticleId))
                    continue;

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
                    cabinet is null ? null : JsonSerializer.SerializeToElement(new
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
