using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Xml;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HearingPublicationCapacityException(int reports, int limit)
    : IOException($"Le catalogue indique {reports} rapports pour cette fenêtre, au-delà de la limite de {limit}. Réduisez la fenêtre de publication.");

internal sealed partial class CanonicalImports(
    SnapshotStore store, IEnumerable<ISourceConnector> connectors, CanonicalSenatAgas agas,
    DecpConnector decp, DecpObservations contracts, CanonicalLegalUnits legalUnits,
    ParliamentVoteObservations ballots, ParliamentAmendmentObservations amendments,
    JorfCatalogueReader jorfCatalogue, TimeProvider clock, NpgsqlDataSource dataSource,
    CanonicalHatvpParliamentIdentity hatvpParliament, IdentityProjection projection, CanonicalHatvpMunicipalRegistry municipalRegistry,
    CanonicalRneObservations rne, AssembleeHearingConnector hearings, AssembleeHearingAnalysisEnrichment assemblyAnalysis,
    SenatHearingObservations senateHearings,
    SenateHearingAnalysisEnrichment senateAnalysis, EcologieBiographyAnalysisEnrichment ecologieAnalysis,
    BercyBiographyAnalysisEnrichment bercyAnalysis, HatvpDeclarationAnalysis hatvpDeclarations,
    FranceInvestStudiesConnector franceInvest, GroupeSosNewsConnector groupeSos, JorfArchiveMeasures jorfMeasures,
    JorfConnector jorf,
    ILogger<CanonicalImports> logger)
{
    private const int DefaultHatvpProofCount = 24;
    private const int JorfCatchUpLimit = 3;
    private const int HearingReportLimit = 64;
    private const int HearingPublicationDays = 7;
    private const string HearingPublicationPrefix = "publication:";

    public static bool IsSupported(string source, string selector) => source switch
    {
        EntrepriseConnector.Source or InpiConnector.Source => EntrepriseConnector.IsSiren(selector),
        DecpConnector.Source => selector == "" ||
            (selector.Length == 4 && DateOnly.TryParseExact(selector + "-01-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) ||
            (selector.Length == 7 && DateOnly.TryParseExact(selector + "-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)),
        JorfConnector.Source => selector is "" or "auto" || JorfConnector.IsArchiveSelector(selector),
        JorfAttributionObservations.Source => selector is "" or "stock",
        AssembleeHearingConnector.Source => selector == "auto" || ParseHearingSelector(selector).HasValue
            || ParseHearingPublicationWindow(selector).HasValue,
        SenatHearingObservations.Source => selector == "auto" || SenatHearingObservations.IsSupportedSelector(selector) ||
            SenatHearingObservations.ParseArchiveSelector(selector).HasValue,
        FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source =>
            selector == "auto" || ParsePublicationDateWindow(selector).HasValue,
        CanonicalHatvpParliamentIdentity.Source => selector == "" || (int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture,
            out var count) && count is >= 1 and <= CanonicalHatvpParliamentIdentity.BatchLimit),
        AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource => selector == "" ||
            TryAmendmentYear(source, selector, out _),
        SenatAgasConnector.Source or AssembleeVotes.Source or SenatVotes.Source or
        CanonicalHatvpMunicipalRegistry.Source or EcologieBiographyConnector.Source or
        BercyBiographyConnector.Source or HatvpConnector.Source => selector == "",
        _ => selector == "" && CanonicalSnapshotSources.Find(source) is not null
    };

    public async Task<SnapshotResult> ImportAsync(string source, string selector, CancellationToken token,
        CollectionLease? lease = null)
    {
        if (!IsSupported(source, selector))
            throw new ArgumentException("Source ou paramètre de collecte invalide.", nameof(selector));

        switch (source)
        {
            case SenatAgasConnector.Source:
                return await store.AcceptAgasAsync(await agas.CollectAsync(token), token, lease);
            case DecpConnector.Source:
                return await ImportContractsAsync(selector, token, lease);
            case EntrepriseConnector.Source:
                if (lease is not null)
                    throw new InvalidOperationException("La collecte automatique des entreprises utilise la file d’enrichissement.");
                var collected = await legalUnits.CollectAsync(selector, token);
                return collected.Snapshot is { } snapshot && collected.Details is { } details
                    ? await store.AcceptLegalUnitAsync(snapshot, details, token)
                    : new SnapshotResult(null, 0, collected.Outcome, 0);
            case AssembleeVotes.Source or SenatVotes.Source:
                return await store.AcceptParliamentAsync(source, ballots.ReadAsync(source, token), token, lease);
            case AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource:
                var currentYear = clock.GetUtcNow().Year;
                var year = selector == "" ? currentYear : int.Parse(selector, CultureInfo.InvariantCulture);
                if (year > currentYear)
                    throw new ArgumentOutOfRangeException(nameof(selector), "L’année de collecte est dans le futur.");
                return await store.AcceptAmendmentsAsync(source, year, amendments.ReadAsync(source, year, token), token, lease);
            case AssembleeHearingConnector.Source:
                return await ImportAssembleeHearingsAsync(selector, token, lease);
            case EcologieBiographyConnector.Source:
                return await ecologieAnalysis.QueueAsync(lease, token);
            case BercyBiographyConnector.Source:
                return await bercyAnalysis.QueueAsync(lease, token);
            case HatvpConnector.Source:
                return await hatvpDeclarations.CollectAsync(lease, token);
            case SenatHearingObservations.Source:
                if (selector == "auto")
                    return await ImportSenateHearingCatalogueAsync(await senateHearings.ReadRecentReportsAsync(token), token, lease);
                if (SenatHearingObservations.ParseArchiveSelector(selector) is { } window)
                    return await ImportSenateHearingCatalogueAsync(
                        await senateHearings.ReadArchivedReportsAsync(window.From, window.Through, token), token, lease);
                var manual = await senateHearings.ReadManualReportAsync(selector, senateAnalysis.FindManualSelection(selector), token);
                return await ImportSenateHearingAnalysisAsync(manual, null, token, lease);
            case FranceInvestStudiesConnector.Source:
                return await ImportFranceInvestStudiesAsync(selector, token, lease);
            case GroupeSosNewsConnector.Source:
                return await ImportGroupeSosNewsAsync(selector, token, lease);
            case JorfConnector.Source:
                return selector == "auto"
                    ? await CatchUpJorfAsync(token, lease)
                    : await ImportJorfAsync(selector == "" ? "stock" : selector, token, lease);
            case JorfAttributionObservations.Source:
                return await JorfAttributionObservations.CollectAsync(jorf, store, token, lease);
            case CanonicalHatvpParliamentIdentity.Source:
                var limit = selector == "" ? DefaultHatvpProofCount : int.Parse(selector, CultureInfo.InvariantCulture);
                await projection.PublishHatvpParliamentChecksAsync(lease, token);
                var (checkedProofs, failure) = await hatvpParliament.CollectAsync(limit, token, lease);
                await projection.PublishHatvpParliamentChecksAsync(lease, token);
                if (failure is not null)
                    ExceptionDispatchInfo.Throw(failure);
                return new SnapshotResult(null, 0, "checked", checkedProofs);
            case CanonicalHatvpMunicipalRegistry.Source:
                return new SnapshotResult(null, 0, "checked", await municipalRegistry.CollectAsync(token, lease));
            case InpiConnector.Source:
                return await store.AcceptAsync(await rne.ReadAsync(selector, token), token, lease);
            default:
                var connector = connectors.Single(item => item.SourceKey == source);
                return await store.AcceptAsync(await connector.ReadAsync(token), token, lease);
        }
    }

    public async Task<SnapshotResult> ImportCadaAsync(string manifestPath, string documentPath, CancellationToken token) =>
        await store.AcceptAsync(await CanonicalCadaObservations.ReadAsync(manifestPath, documentPath, token), token);

    private static (DateOnly Date, string? ReportKey)? ParseHearingSelector(string selector)
    {
        var parts = selector.Split('/', 2);
        if (!DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;

        var reportKey = parts.Length == 2 ? parts[1] : null;
        return reportKey is null || AssembleeHearingConnector.IsReportKey(reportKey) ? (date, reportKey) : null;
    }

    internal static (DateOnly From, DateOnly Through)? ParseHearingPublicationWindow(string selector)
    {
        if (!selector.StartsWith(HearingPublicationPrefix, StringComparison.Ordinal))
            return null;

        var dates = selector[HearingPublicationPrefix.Length..].Split("..", 2);
        if (dates.Length != 2 ||
            !DateOnly.TryParseExact(dates[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(dates[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through) ||
            through.DayNumber - from.DayNumber is < 0 or >= AssembleeHearingConnector.MaxWindowDays)
            return null;

        return (from, through);
    }

    private async Task<SnapshotResult> ImportAssembleeHearingsAsync(
        string selector, CancellationToken token, CollectionLease? lease)
    {
        var today = AssembleeHearingConnector.CivilDate(clock.GetUtcNow());
        var recent = selector == "auto";
        var window = recent
            ? (From: today.AddDays(1 - HearingPublicationDays), Through: today)
            : ParseHearingPublicationWindow(selector);
        if (window is { } publication)
        {
            if (publication.Through > today)
                throw new InvalidDataException("La fenêtre de publication des rapports de l’Assemblée se termine dans le futur.");

            var editions = await hearings.ReadPublishedCatalogueAsync(publication.From, publication.Through, token);
            if (!recent && editions.Reports.Count > HearingReportLimit)
                throw new HearingPublicationCapacityException(editions.Reports.Count, HearingReportLimit);

            foreach (var key in editions.InvalidPublications)
                logger.LogWarning("Rapport d’audition {Report} non importé. La date de publication web est invalide.", key);
            return await ImportHearingReportsAsync(editions.Reports, token, lease, editions.InvalidPublications.Count > 0);
        }

        var (depositedOn, reportKey) = ParseHearingSelector(selector)!.Value;
        if (reportKey is not null)
        {
            var report = await hearings.ReadDepositedReportAsync(depositedOn, reportKey, token);
            if (report is not { PublishedAt: not null })
                throw new InvalidDataException(
                    $"Le catalogue n’indique aucune publication web pour le rapport {reportKey} à la date de dépôt {depositedOn:yyyy-MM-dd}.");

            return await ImportHearingReportsAsync([report], token, lease);
        }

        var catalogue = await hearings.ReadCatalogueAsync(depositedOn, depositedOn, token);
        var published = catalogue.Where(report => report.PublishedAt.HasValue).ToArray();
        if (published.Length > HearingReportLimit)
            throw new InvalidDataException(
                $"Le catalogue indique {published.Length} rapports publiés pour le {depositedOn:yyyy-MM-dd}, au-delà de la limite de {HearingReportLimit}. Fournir un rapport avec YYYY-MM-DD/<clé du rapport>.");
        return await ImportHearingReportsAsync(published, token, lease);
    }

    private async Task<SnapshotResult> ImportHearingReportsAsync(
        IReadOnlyList<AssembleeHearingReport> published, CancellationToken token, CollectionLease? lease, bool catalogueError = false)
    {
        var summary = new SnapshotResult(null, 0, "no-result", 0);
        var queued = false;
        var failed = catalogueError;
        foreach (var report in published)
        {
            SnapshotResult result;
            try
            {
                result = await assemblyAnalysis.QueueAsync(report, lease, token);
            }
            catch (Exception error) when (error is InvalidDataException
                or HttpRequestException
            {
                StatusCode: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound or HttpStatusCode.Gone
            })
            {
                failed = true;
                logger.LogWarning("Rapport d’audition {Report} non importé. {Reason}", report.Key, error.Message);
                continue;
            }

            logger.LogInformation("Rapport d’audition {Report} {Outcome}, révision {Revision}. {Count} observations.",
                report.Key, result.Outcome, result.Revision, result.Observations);
            if (lease is not null && result.Outcome == "preserved-current-edition")
                result = result with { Outcome = "unchanged" };
            if (published.Count == 1 && !catalogueError)
                return result;

            failed |= result.Outcome is "transfer-pending" or "input-too-large";
            queued |= result.Outcome == "analysis-queued";
            if (result.Revision > summary.Revision)
                summary = summary with { Revision = result.Revision };
            if (summary.Outcome != "unchanged")
                summary = summary with { Outcome = result.Outcome };
        }

        if (failed)
            return summary with { Outcome = "invalid-edition" };
        return queued ? summary with { Outcome = "analysis-queued" } : summary;
    }

    private async Task<SnapshotResult> ImportSenateHearingCatalogueAsync(
        SenateHearingCatalogue catalogue, CancellationToken token, CollectionLease? lease)
    {
        var summary = new SnapshotResult(null, 0, "no-result", 0);
        var accepted = false;
        var failed = catalogue.InvalidRows.Count > 0;
        if (failed)
            logger.LogWarning("Lignes non reconnues dans le catalogue des rapports du Sénat. {Rows}",
                string.Join(", ", catalogue.InvalidRows));
        foreach (var report in catalogue.Reports)
        {
            SenateHearingEdition edition;
            try
            {
                edition = await senateHearings.ReadCatalogueReportAsync(report, token, senateAnalysis.FindCatalogueSelection);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidDataException or IOException or OperationCanceledException
                    or HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests })
            {
                failed = true;
                logger.LogWarning("Rapport d’audition du Sénat {Report} non importé. {Reason}", report.Url.AbsolutePath, error.Message);
                continue;
            }

            if (edition.AnalysisRequested)
            {
                var outcome = (await ImportSenateHearingAnalysisAsync(edition, report, token, lease)).Outcome;
                logger.LogInformation("Analyse des auditions du rapport du Sénat {Report} découvert par catalogue. {Outcome}.",
                    report.Url.AbsolutePath, outcome);
                if (outcome is "analysis-queued" or "unchanged")
                    summary = summary with { Outcome = "unchanged" };
                else if (outcome is not ("withdrawn" or "superseded"))
                    failed = true;
                continue;
            }

            if (edition.Snapshot is not { } snapshot)
            {
                if (await store.HasCurrentScopeAsync(SenatHearingObservations.Source, edition.Scope, token))
                {
                    failed = true;
                    logger.LogWarning("La nouvelle édition du rapport du Sénat {Report} ne permet pas de vérifier les affiliations déjà importées.",
                        report.Url.AbsolutePath);
                }
                continue;
            }

            var result = await store.AcceptSenateHearingAsync(snapshot, report.Url.AbsoluteUri, fromCatalogue: true, token, lease);
            if (result.Outcome == "no-result")
                continue;
            logger.LogInformation("Rapport d’audition du Sénat découvert par catalogue {Report} {Outcome}, révision {Revision}. {Count} observations.",
                report.Url.AbsolutePath, result.Outcome, result.Revision, result.Observations);
            failed |= result.Outcome == "partial";
            accepted |= result.Outcome == "accepted";
            if (result.BatchId is not null && result.Revision >= summary.Revision)
                summary = summary with { BatchId = result.BatchId, Revision = result.Revision };
            if (summary.Outcome != "unchanged")
                summary = summary with { Outcome = result.Outcome };
            summary = summary with { Observations = summary.Observations + result.Observations };
        }

        if (failed)
            return summary with { Outcome = "partial" };
        return accepted ? summary with { Outcome = "accepted" } : summary;
    }

    private async Task<SnapshotResult> ImportSenateHearingAnalysisAsync(SenateHearingEdition edition, SenateHearingReport? report,
        CancellationToken token, CollectionLease? lease)
    {
        if (edition.AnalysisInput is { } input)
            return await senateAnalysis.QueueAsync(input, report, lease, token);

        if (edition.AppendixDocument is { } appendix &&
            await store.ReadSenateAnalysisEditionAsync(appendix.Document, appendix.Cover, token) is { } current)
            return current;

        return new SnapshotResult(null, 0, "transfer-pending", 0);
    }

    private static bool TryAmendmentYear(string source, string selector, out int year) =>
        int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out year) &&
        year >= (source == AmendmentsConnector.AssembleeSource ? 2024 : 2001);

    private async Task<SnapshotResult> ImportContractsAsync(string period, CancellationToken token, CollectionLease? lease)
    {
        if (period == "")
        {
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var editions = await decp.ReadEditionsAsync(today, [], token);
            period = editions.Single().Month;
        }

        (int Received, int Rejected) counts = default;
        var records = contracts.ReadAsync(period, token, (received, rejected) => counts = (received, rejected));
        return await store.AcceptProcurementAsync(period, records, token, () => counts, lease);
    }

    private async Task<SnapshotResult> ImportJorfAsync(string selector, CancellationToken token, CollectionLease? lease,
        JorfStockEdition? stockEdition = null)
    {
        var result = await jorfMeasures.ImportAsync(selector, stockEdition, lease, token);
        logger.LogInformation("Archive JORF {Archive} {Outcome}, révision {Revision}.",
            stockEdition?.Filename ?? selector, result.Outcome, result.Revision);
        return result;
    }

    private async Task<SnapshotResult> CatchUpJorfAsync(CancellationToken token, CollectionLease? lease)
    {
        var catalogue = await jorfCatalogue.ReadAsync(token);
        var edition = catalogue.StockEdition;
        JorfStock? acceptedStock;
        bool stagedStock;
        var listed = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            acceptedStock = await connection.QuerySingleOrDefaultAsync<JorfStock>(new CommandDefinition("""
                SELECT batch.id, batch.revision, batch.edition_order AS EditionOrder, document.url,
                       coalesce(substring(document.version FROM '^rules:([0-9]{1,9}):stock(?::|$)')::integer, 0) AS MappingRevision,
                       EXISTS (SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = document.id) AS Withdrawn
                FROM ingestion.batch AS batch
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE batch.source = @source AND batch.publication_mode = 'snapshot'
                  AND batch.coverage_start = DATE '1990-01-01' AND batch.coverage_end = batch.edition_order::date
                ORDER BY batch.edition_order DESC, batch.revision DESC
                LIMIT 1
                """, new { source = JorfConnector.Source }, transaction, cancellationToken: token));
            stagedStock = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT FROM ingestion.jorf_analysis_archive WHERE (selector, filename) = ('stock', @Filename))
                """, new { edition.Filename }, transaction, cancellationToken: token));

            foreach (var archive in catalogue.DailyArchives)
            {
                if (JorfConnector.TryDailyEditionOrder(archive, out var order))
                    listed.TryAdd(archive, order);
            }

            // Remember the listing even if the advertised stock cannot be imported.
            var announced = listed.Where(item => acceptedStock is null || acceptedStock.Withdrawn ||
                item.Value > acceptedStock.EditionOrder).ToArray();
            if (announced.Length > 0)
            {
                if (lease is not null)
                    await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.collection_jorf_daily_issue (archive, edition_order, outcome)
                    SELECT archive, edition_order, 'announced'
                    FROM unnest(@archives::text[], @orders::timestamp[]) AS listed(archive, edition_order)
                    ON CONFLICT (archive) DO NOTHING
                    """, new { archives = announced.Select(item => item.Key).ToArray(), orders = announced.Select(item => item.Value).ToArray() },
                    transaction, cancellationToken: token));
            }

            await transaction.CommitAsync(token);
        }

        if (acceptedStock is not null && acceptedStock.EditionOrder > edition.EditionOrder)
            throw new InvalidDataException("Le stock du catalogue JORF est antérieur au stock complet déjà accepté.");

        var matchingStock = acceptedStock is not null && acceptedStock.EditionOrder == edition.EditionOrder &&
            acceptedStock.Url == edition.Url ? acceptedStock : null;
        if (matchingStock is { Withdrawn: true })
            return new SnapshotResult(null, matchingStock.Revision, "invalid-edition", 0);

        const int dailyExtraction = JorfConnector.AnalysisExtractionVersion;
        var result = !stagedStock && matchingStock is { MappingRevision: >= JorfConnector.MinimumStockExtractionVersion }
            ? new SnapshotResult(matchingStock.Id, matchingStock.Revision, "unchanged", 0)
            : await ImportJorfAsync("stock", token, lease, edition);

        var pendingAnalysis = result.Outcome == "analysis-pending";
        var failedAnalysis = result.Outcome == "analysis-failed";
        var stockIncomplete = result.BatchId is null || result.Outcome is not ("accepted" or "unchanged");
        var stockOrder = edition.EditionOrder;
        if (stockIncomplete)
        {
            if (acceptedStock is null || acceptedStock.Withdrawn)
                return pendingAnalysis || failedAnalysis ? result : new SnapshotResult(null, result.Revision, "invalid-edition", 0);

            stockOrder = acceptedStock.EditionOrder;
            result = new SnapshotResult(acceptedStock.Id, acceptedStock.Revision, "unchanged", 0);
        }

        JorfDaily[] accepted;
        Dictionary<string, JorfDailyIssue> issues;
        HashSet<string> staged;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            using var state = await connection.QueryMultipleAsync(new CommandDefinition("""
                SELECT batch.id, batch.revision, batch.edition_order AS EditionOrder, document.external_id AS Archive,
                       coalesce(substring(document.version FROM '^rules:([0-9]{1,9}):daily$')::integer, 0) AS MappingRevision,
                       EXISTS (SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = document.id) AS Withdrawn
                FROM ingestion.batch AS batch
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE batch.source = @source AND batch.publication_mode = 'incremental' AND batch.publication_scope = '';
                SELECT archive, edition_order AS EditionOrder, outcome, last_checked_at AS LastCheckedAt,
                       last_checked_mapping_revision AS LastCheckedMappingRevision
                FROM ingestion.collection_jorf_daily_issue;
                SELECT filename FROM ingestion.jorf_analysis_archive WHERE selector = filename;
                """, new { source = JorfConnector.Source }, cancellationToken: token));
            accepted = (await state.ReadAsync<JorfDaily>()).ToArray();
            issues = (await state.ReadAsync<JorfDailyIssue>()).ToDictionary(issue => issue.Archive, StringComparer.Ordinal);
            staged = (await state.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
        }

        if (accepted.MaxBy(daily => daily.Revision) is { } lastDaily && lastDaily.Revision > result.Revision)
            result = new SnapshotResult(lastDaily.Id, lastDaily.Revision, result.Outcome, result.Observations);

        var acceptedOrders = accepted.Select(daily => daily.EditionOrder).ToHashSet();
        var settledOrders = accepted.Where(daily => daily.Withdrawn ||
                (daily.MappingRevision >= JorfConnector.ExtractionVersion && !staged.Contains(daily.Archive)))
            .Select(daily => daily.EditionOrder).ToHashSet();
        var unavailableReplay = accepted.Any(daily => daily.EditionOrder > stockOrder && !settledOrders.Contains(daily.EditionOrder) &&
            !listed.ContainsKey(daily.Archive) && !staged.Contains(daily.Archive) &&
            issues.GetValueOrDefault(daily.Archive)?.Outcome != "withdrawn");
        // An older notice may carry a removal outside the current stock's publication window.
        var openIssues = issues.Values.Where(issue => !settledOrders.Contains(issue.EditionOrder) &&
            issue.Outcome is not ("withdrawn" or "covered-by-stock")).ToArray();
        var pending = openIssues.Where(issue => listed.ContainsKey(issue.Archive) || staged.Contains(issue.Archive) ||
            (issue.EditionOrder <= stockOrder && issue.Outcome != "archive-unavailable")).ToArray();
        var unresolved = openIssues.Where(issue => !issue.NeedsFirstCheck(dailyExtraction) ||
            ((issue.EditionOrder <= stockOrder || !acceptedOrders.Contains(issue.EditionOrder)) &&
             (issue.Outcome != "announced" || (!listed.ContainsKey(issue.Archive) && !staged.Contains(issue.Archive)))))
            .Select(issue => issue.Archive).ToHashSet(StringComparer.Ordinal);
        var untried = pending.Count(issue => issue.NeedsFirstCheck(dailyExtraction));
        var acceptedInRun = result.Outcome == "accepted";
        // Existing article ordering allows a later issue to be accepted while an earlier file is invalid.
        foreach (var issue in pending.OrderBy(issue => issue.NeedsFirstCheck(dailyExtraction) ? (DateTime?)null : issue.LastCheckedAt)
            .ThenBy(issue => acceptedOrders.Contains(issue.EditionOrder))
            .ThenBy(issue => issue.EditionOrder).Take(JorfCatchUpLimit))
        {
            token.ThrowIfCancellationRequested();
            var archive = issue.Archive;
            var order = issue.EditionOrder;
            if (issue.NeedsFirstCheck(dailyExtraction))
                untried--;

            SnapshotResult daily;
            try
            {
                daily = await ImportJorfAsync(archive, token, lease);
            }
            catch (Exception error) when (error is InvalidDataException or XmlException or EndOfStreamException
                or HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                var outcome = error is HttpRequestException ? "archive-unavailable" : "invalid-edition";
                // Keep the accepted edition's notice state and rotate replay failures behind other work.
                var recorded = await RecordJorfDailyIssueAsync(archive, order,
                    acceptedOrders.Contains(order) && order > stockOrder ? null : outcome, dailyExtraction, lease, token);
                logger.LogWarning("Archive JORF {Archive} {Outcome} ({ErrorType}).",
                    archive, outcome, error.GetType().Name);
                if (recorded == "withdrawn")
                    unresolved.Remove(archive);
                else
                    unresolved.Add(archive);
                continue;
            }

            if (daily.Outcome is "withdrawn" or "superseded")
                await RecordJorfDailyIssueAsync(archive, order,
                    daily.Outcome == "superseded" ? "covered-by-stock" : daily.Outcome, dailyExtraction, lease, token);
            if (daily.Outcome is "analysis-pending" or "analysis-failed")
                await RecordJorfDailyIssueAsync(archive, order, null, dailyExtraction, lease, token);
            pendingAnalysis |= daily.Outcome == "analysis-pending";
            failedAnalysis |= daily.Outcome == "analysis-failed";
            unresolved.Remove(archive);
            acceptedInRun |= daily.Outcome == "accepted";
            if (daily.BatchId is not null && daily.Revision > result.Revision)
                result = daily;
        }

        if (!stockIncomplete && untried > 0)
            return result with { Outcome = "catch-up" };
        if (pendingAnalysis)
            return result with { Outcome = "analysis-pending" };
        if (failedAnalysis)
            return result with { Outcome = "analysis-failed" };
        if (stockIncomplete || unavailableReplay || unresolved.Count > 0)
            return result with { Outcome = acceptedInRun ? "partial" : "invalid-edition" };
        return result with { Outcome = acceptedInRun ? "accepted" : "unchanged" };
    }

    private async Task<string> RecordJorfDailyIssueAsync(string archive, DateTime editionOrder, string? outcome, int mappingRevision,
        CollectionLease? lease, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (lease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
        var recorded = await connection.QuerySingleAsync<string>(new CommandDefinition("""
            INSERT INTO ingestion.collection_jorf_daily_issue AS issue
                (archive, edition_order, outcome, last_checked_mapping_revision)
            VALUES (@archive, @editionOrder, coalesce(@outcome, 'announced'), @mappingRevision)
            ON CONFLICT (archive) DO UPDATE
            SET outcome = CASE WHEN @outcome IS NULL OR (issue.outcome = 'withdrawn' AND EXCLUDED.outcome = 'archive-unavailable')
                               THEN issue.outcome ELSE EXCLUDED.outcome END,
                last_checked_at = clock_timestamp(),
                last_checked_mapping_revision = @mappingRevision
            RETURNING outcome
            """, new { archive, editionOrder, outcome, mappingRevision },
            transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return recorded;
    }

    private sealed record JorfStock(Guid Id, long Revision, DateTime EditionOrder, string Url, int MappingRevision, bool Withdrawn);
    private sealed record JorfDaily(Guid Id, long Revision, DateTime EditionOrder, string Archive, int MappingRevision, bool Withdrawn);
    private sealed record JorfDailyIssue(string Archive, DateTime EditionOrder, string Outcome, DateTime LastCheckedAt,
        int? LastCheckedMappingRevision)
    {
        public bool NeedsFirstCheck(int extraction) => LastCheckedMappingRevision is null || LastCheckedMappingRevision < extraction;
    }
}
