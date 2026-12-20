using AngleSharp.Html.Parser;
using System.Globalization;
using System.Security.Cryptography;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal sealed class AssembleeHearingReader(AssembleeHearingConnector assembly, HearingCollectionWindows windows,
    TimeProvider clock) : HearingReader(Definition)
{
    private static readonly DateOnly LegislatureStart = new(2024, 7, 18);
    internal const string SearchKind = "assemblee-affiliation-search";
    internal static readonly HearingSource Definition = new(AssembleeHearingConnector.Source,
        SearchKind, "Canonical:AssemblyReading:Authorizations", new(ReadAssembleeAnnex, AcceptsReviewedSplit: true, Report: AssembleeHearingPage.Format), IsSelector, services =>
        {
            services.TryAddSingleton<AssembleeHearingConnector>();
            services.TryAddEnumerable(ServiceDescriptor.Transient<HearingReader, AssembleeHearingReader>());
        });

    internal override HearingSearchCursor InitialCursor => new("assembly");
    internal override int PagesPerAttempt => 5;
    private DateOnly Today => AssembleeHearingConnector.CivilDate(clock.GetUtcNow());

    private static bool IsSelector(string selector)
    {
        if (selector is "auto" or "archive")
            return true;
        if (selector.StartsWith("publication:", StringComparison.Ordinal))
            return ParseWindow(selector["publication:".Length..]) is not null;
        if (selector.StartsWith("archive-retry:", StringComparison.Ordinal))
            return ParseWindow(selector["archive-retry:".Length..]) is { } retry && retry.To.DayNumber - retry.From.DayNumber < 7;
        var parts = selector.Split('/');
        return parts.Length is 1 or 2 && ReadDay(parts[0]) is { } value && value >= LegislatureStart &&
            (parts.Length == 1 || AssembleeHearingConnector.IsReportKey(parts[1]));
    }

    private static (DateOnly From, DateOnly To)? ParseWindow(string selector)
    {
        var parts = selector.Split("..", StringSplitOptions.None);
        return parts is [var first, var last] && ReadDay(first) is { } from && ReadDay(last) is { } to &&
            from >= LegislatureStart && to.DayNumber - from.DayNumber is >= 0 and < 31 ? (from, to) : null;
    }

    private static DateOnly? ReadDay(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var day) ? day : null;

    internal override IEnumerable<string> ScheduledSelectors(IConfiguration configuration)
    {
        yield return "auto";
        if (configuration.GetValue($"Sync:Sources:{Adapter.Source}-archive", true))
            yield return "archive";
    }

    internal override async Task<HearingCollection> CollectAsync(string selector, bool scheduled, CancellationToken token)
    {
        var archive = selector == "archive" || selector.StartsWith("archive-retry:", StringComparison.Ordinal);
        if (selector == "auto" || archive || selector.StartsWith("publication:", StringComparison.Ordinal))
        {
            var window = selector == "auto" ? await RecentWindowAsync(token) :
                selector == "archive" ? await ArchiveWindowAsync(scheduled, token) : ParseWindow(selector.Split(':', 2)[1]);
            if (window is null)
                return new([]);
            if (window.Value.To > Today)
                throw new InvalidDataException("La fenêtre de publication se termine dans le futur.");
            var catalogue = await assembly.ReadPublishedCatalogueAsync(window.Value.From, window.Value.To, token);
            return new(catalogue.Reports.Select(Read).ToArray(), catalogue.InvalidPublications.Count, window, archive, selector == "auto");
        }
        var parts = selector.Split('/');
        var day = ReadDay(parts[0])!.Value;
        if (day > Today)
            throw new InvalidDataException("Le dépôt demandé est dans le futur.");
        if (parts.Length == 2)
        {
            var report = await assembly.ReadDepositedReportAsync(day, parts[1], token);
            return report is null ? new([new(_ => Task.FromResult<HearingAsset?>(null))]) : new([Read(report)]);
        }
        return new((await assembly.ReadCatalogueAsync(day, day, token)).Select(Read).ToArray());
    }

    private HearingRead Read(AssembleeHearingReport report) => new(async token => await assembly.ReadAssetAsync(report, token));

    private async Task<(DateOnly From, DateOnly To)> RecentWindowAsync(CancellationToken token)
    {
        if (await windows.PendingAsync(Adapter.Source, false, LegislatureStart, token) is { } retry)
            return retry;
        var last = await windows.LatestRecentAsync(Adapter.Source, token);
        var today = Today;
        var start = Max(LegislatureStart, today.AddDays(-6));
        if (last is { } covered && covered < start)
            start = Max(LegislatureStart, covered.AddDays(1));
        var through = start.AddDays(6);
        return (start, through < today ? through : today);
    }

    private async Task<(DateOnly From, DateOnly To)?> ArchiveWindowAsync(bool scheduled, CancellationToken token)
    {
        var earliest = LegislatureStart;
        if (scheduled)
        {
            if (await windows.EarliestRequestedAsync(token) is not { } requested)
                return null;
            earliest = Max(earliest, requested.AddDays(1));
        }
        if (await windows.PendingAsync(Adapter.Source, true, earliest, token) is { } retry)
            return retry;
        // A manually retried old window cannot skip the uncollected interval above it.
        var to = Today.AddDays(-7);
        foreach (var covered in await windows.ArchiveWindowsAsync(Adapter.Source, earliest, token))
        {
            if (covered.To < to)
                break;
            if (covered.From <= to)
                to = covered.From.AddDays(-1);
        }
        return to < earliest ? null : (Max(earliest, to.AddDays(-6)), to);
    }

    private static DateOnly Max(DateOnly left, DateOnly right) => left > right ? left : right;

    internal override async Task<HearingAsset?> RefreshAsync(HearingEditionReference reference, CancellationToken token)
    {
        if (reference.Deposit is { } deposit && await assembly.ReadDepositedReportAsync(deposit, reference.Scope, token) is { } report)
            return await assembly.ReadAssetAsync(report, token);
        return null;
    }

    internal override async Task<HearingEvidence> ReadEvidenceAsync(HearingEditionReference reference, HearingReference? hearing,
        ReportPage? page, CancellationToken token)
    {
        var asset = await RefreshAsync(reference, token);
        return new(asset, asset is not null && page is not null ? await assembly.ReadPdfAsync(reference.Scope, token) : null);
    }

    internal override async Task<HearingReading?> PrepareReadingAsync(HearingAsset asset, ObservationDocument edition,
        string grant, HearingPassage[] passages, CancellationToken token)
    {
        if (grant.Split('|') is not [_, _, var locator])
            return await base.PrepareReadingAsync(asset, edition, grant, passages, token);
        if (passages.Any(p => p.Hearing is not null) || !locator.StartsWith("page:", StringComparison.Ordinal) ||
            !int.TryParse(locator[5..], CultureInfo.InvariantCulture, out var number) || number <= 0 ||
            !ReadPageLocators(passages.Select(p => p.Locator).ToArray(), out var anchor, out var paragraphs))
            return null;
        var pdf = await assembly.ReadPdfAsync(asset.Scope, token);
        var sha = Convert.ToHexStringLower(SHA256.HashData(pdf));
        var url = asset.Document.Url[..^5] + $".pdf#page={number}";
        var page = new ReportPage(number, asset.Document.Sha256, asset.Document.Url + "#" + anchor, paragraphs);
        return AssembleeHearingPage.Matches(page, pdf, sha, url, passages.Select(p => p.Text).ToArray())
            ? new(edition with { Url = url, Sha256 = sha, Version = AssembleeHearingPage.Format.VersionPrefix + asset.Document.Sha256 }, Page: page) : null;
    }

    private static bool ReadPageLocators(string[] locators, out string anchor, out int[] paragraphs)
    {
        anchor = "";
        paragraphs = new int[locators.Length];
        for (var index = 0; index < locators.Length; index++)
        {
            var parts = locators[index].Split('@');
            if (parts is not [var section, var ordinal] || !ordinal.StartsWith('p') ||
                !int.TryParse(ordinal.AsSpan(1), CultureInfo.InvariantCulture, out paragraphs[index]) ||
                paragraphs[index] <= 0 || index > 0 && (section != anchor || paragraphs[index] <= paragraphs[index - 1]))
                return false;
            anchor = section;
        }
        return true;
    }

    internal override async Task<HearingSearchPage> SearchAsync(HearingSearchQuery query, HearingSearchCursor cursor,
        CancellationToken token)
    {
        var result = await assembly.SearchPublishedReportsAsync(query.GivenName, query.FamilyName,
            query.After, query.Through, cursor.Page is null ? null : new Uri(cursor.Page), token);
        return new(result.Reports.Select(Read).ToArray(), result.NextPage is { } next ? new(cursor.Stage, next.AbsoluteUri) : null,
            new(result.Total, result.ResultIds), result.Incomplete);
    }

    private static HearingPassage[]? ReadAssembleeAnnex(HearingAnnexProof annex, byte[] original)
    {
        if (!AssembleeHearingConnector.IsReportKey(annex.Scope) ||
            annex.Url != AssembleeHearingConnector.OfficialReportUrl(annex.Scope).AbsoluteUri ||
            annex.Cover != annex.Url || !HearingAnnexProof.CompleteHtml(original))
            return null;
        using var stream = new MemoryStream(original);
        using var html = new HtmlParser().ParseDocument(stream);
        return AssembleeHearingConnector.ReadAnchoredPassages(html, annex.Scope, CancellationToken.None);
    }

}
