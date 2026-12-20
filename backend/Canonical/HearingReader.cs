using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed record HearingSource(string Source, string SearchKind, string Authorizations, HearingProofAdapter Proof,
    Func<string, bool> IsSelector, Action<IServiceCollection> Register, bool HasArchivedReadings = false)
{
    internal static IReadOnlyList<HearingSource> BuiltIn { get; } = Array.AsReadOnly(new[]
    {
        AssembleeHearingReader.Definition, SenateHearingReader.Definition
    });
}

internal sealed record HearingEditionReference(string Scope, string Url, string Cover, DateOnly? Deposit);
internal sealed record HearingReading(ObservationDocument Document, HearingReference? Hearing = null, ReportPage? Page = null);
internal sealed record HearingEvidence(HearingAsset? Edition, byte[]? Pdf = null);
internal sealed record HearingCollection(IReadOnlyList<HearingRead> Reports, int InvalidRows = 0,
    (DateOnly From, DateOnly To)? Window = null, bool Archive = false, bool Automatic = false);
internal sealed record HearingRead(Func<CancellationToken, Task<HearingAsset?>> Read);
internal sealed record HearingSearchQuery(string GivenName, string FamilyName, DateOnly After, DateOnly Through);
internal sealed record HearingSearchCursor(string Stage, string? Page = null, int Offset = 0);
internal sealed record HearingSearchPagination(int? Total, IReadOnlyList<string> ResultIds);
internal sealed record HearingSearchPage(IReadOnlyList<HearingRead> Reports, HearingSearchCursor? Next,
    HearingSearchPagination? Pagination = null, bool Incomplete = false);

internal abstract class HearingReader(HearingSource source)
{
    internal HearingSource Adapter { get; } = source;
    internal abstract HearingSearchCursor InitialCursor { get; }
    internal abstract int PagesPerAttempt { get; }
    internal virtual IEnumerable<string> ScheduledSelectors(IConfiguration configuration) => ["auto"];
    internal abstract Task<HearingCollection> CollectAsync(string selector, bool scheduled, CancellationToken token);
    internal abstract Task<HearingAsset?> RefreshAsync(HearingEditionReference reference, CancellationToken token);
    internal abstract Task<HearingEvidence> ReadEvidenceAsync(HearingEditionReference reference, HearingReference? hearing,
        ReportPage? page, CancellationToken token);
    internal abstract Task<HearingSearchPage> SearchAsync(HearingSearchQuery query, HearingSearchCursor cursor,
        CancellationToken token);

    internal virtual Task<HearingReading?> PrepareReadingAsync(HearingAsset asset, ObservationDocument edition,
        string grant, HearingPassage[] passages, CancellationToken token) => Task.FromResult<HearingReading?>(
            grant.Split('|').Length == 2 && passages.All(p => p.Hearing is null) ? new(edition) : null);

    internal virtual Task<string> ReplayArchivedAsync(CancellationToken token) => Task.FromResult("unchanged");
}
