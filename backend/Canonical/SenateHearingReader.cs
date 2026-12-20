using Demotrack.Canonical.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal sealed class SenateHearingReader(SenatHearingObservations senate, SenateHearingAnalysisEnrichment archive) : HearingReader(Definition)
{
    internal const string SearchKind = "senate-affiliation-search";
    internal static readonly HearingSource Definition = new(SenatHearingObservations.Source,
        SearchKind, "Canonical:SenateReading:Authorizations", new(ReadSenateAnnex, RequiredAnnexPositionKind: "professional_affiliation", Minutes: SenateHearingMinutes.Matches),
        selector => selector == "auto" || SenatHearingObservations.IsSupportedSelector(selector) ||
            SenatHearingObservations.ParseArchiveSelector(selector) is not null, services =>
        {
            services.TryAddSingleton<SenatHearingObservations>();
            services.TryAddSingleton<SenateHearingAnalysisEnrichment>();
            services.TryAddEnumerable(ServiceDescriptor.Transient<HearingReader, SenateHearingReader>());
        }, HasArchivedReadings: true);

    internal override HearingSearchCursor InitialCursor => new("senate-global");
    internal override int PagesPerAttempt => 6;

    internal override async Task<HearingCollection> CollectAsync(string selector, bool scheduled, CancellationToken token)
    {
        if (SenatHearingObservations.IsSupportedSelector(selector))
        {
            var edition = await senate.ReadManualReportAsync(selector, token);
            return new([new(_ => Task.FromResult(edition.Asset))]);
        }
        var selection = SenatHearingObservations.ParseArchiveSelector(selector);
        var catalogue = selection is { } period ? await senate.ReadArchivedReportsAsync(period.From, period.Through, token) :
            await senate.ReadRecentReportsAsync(token);
        return new(catalogue.Reports.Select(report => new HearingRead(async ct => (await senate.ReadCatalogueReportAsync(report, ct)).Asset)).ToArray(),
            catalogue.InvalidRows.Count, selection, Automatic: selector == "auto");
    }

    internal override async Task<HearingAsset?> RefreshAsync(HearingEditionReference reference, CancellationToken token)
    {
        var url = new Uri(reference.Cover);
        var edition = url.AbsolutePath.StartsWith("/compte-rendu-commissions/", StringComparison.Ordinal) ?
            await senate.ReadCommissionMinutesAsync(url, token) : await senate.ReadCatalogueReportAsync(new SenateHearingReport(url), token);
        return edition.Asset;
    }

    internal override async Task<HearingEvidence> ReadEvidenceAsync(HearingEditionReference reference, HearingReference? hearing,
        ReportPage? page, CancellationToken token)
    {
        var url = new Uri(reference.Url);
        var read = hearing is not null ? await senate.ReadCommissionMinutesAsync(url, token) :
            url.AbsolutePath.EndsWith(".pdf", StringComparison.Ordinal) ?
                await senate.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(reference.Cover)), token) :
                await senate.ReadManualReportAsync(url.AbsolutePath, token);
        return new(read.Asset);
    }

    internal override Task<HearingReading?> PrepareReadingAsync(HearingAsset asset, ObservationDocument edition,
        string grant, HearingPassage[] passages, CancellationToken token)
    {
        if (!asset.Scope.StartsWith("/compte-rendu-commissions/", StringComparison.Ordinal) && passages.All(p => p.Hearing is null))
            return base.PrepareReadingAsync(asset, edition, grant, passages, token);
        return Task.FromResult<HearingReading?>(grant.Split('|').Length == 2 && passages is [var date, { Hearing: { } reference }] &&
            date.Locator == reference.DateAnchor ? new(edition with { Url = asset.Document.Url + "#" + reference.Paragraph }, reference) : null);
    }

    internal override async Task<HearingSearchPage> SearchAsync(HearingSearchQuery query, HearingSearchCursor cursor,
        CancellationToken token)
    {
        IReadOnlyList<SenateHearingSearchResult> matches;
        HearingSearchCursor? next;
        HearingSearchPagination? pagination = null;
        var incomplete = false;
        if (cursor.Stage == "senate-global")
        {
            var result = await senate.SearchAffiliationsAsync(query.GivenName, query.FamilyName, query.After, query.Through, token);
            // The overview can be a sample. The full category searches establish coverage.
            matches = result.Incomplete ? [] : result.Matches;
            next = result.Incomplete ? new("senate-reports") : null;
        }
        else
        {
            var category = cursor.Stage == "senate-reports" ? SenateHearingSearchKind.Report : SenateHearingSearchKind.CommissionMinutes;
            var page = await senate.ReadAffiliationCategoryPageAsync(query.GivenName, query.FamilyName,
                query.After, query.Through, category, cursor.Offset, token);
            matches = page.Rows.OfType<SenateHearingSearchResult>().ToArray();
            pagination = new(page.Total, page.ResultIds);
            incomplete = page.Incomplete;
            next = page.NextOffset is { } offset ? new(cursor.Stage, Offset: offset) :
                category == SenateHearingSearchKind.Report ? new("senate-minutes") : null;
        }
        return new(matches.Distinct().Select(match => new HearingRead(async ct =>
        {
            var edition = match.Kind == SenateHearingSearchKind.Report ?
                await senate.ReadCatalogueReportAsync(new SenateHearingReport(match.Url), ct) :
                await senate.ReadCommissionMinutesAsync(match.Url, ct);
            return edition.Asset;
        })).ToArray(), next, pagination, incomplete);
    }

    internal override Task<string> ReplayArchivedAsync(CancellationToken token) => archive.ReplayArchivedAsync(token);

    private static HearingPassage[]? ReadSenateAnnex(HearingAnnexProof annex, byte[] original) =>
        annex.DepositedOn is { } deposit
            ? SenatHearingObservations.ProofPassages(annex.Scope, annex.Url, annex.Cover, deposit, original)
            : null;
}
