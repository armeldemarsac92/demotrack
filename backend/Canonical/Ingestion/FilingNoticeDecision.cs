using Claim = Demotrack.Canonical.Ingestion.FilingNoticeRepository.Claim;

namespace Demotrack.Canonical.Ingestion;

// Use facts from the effective document. Neither the delivery source nor
// its observation id is part of the original assertion.
internal sealed record FilingAssertion(string Authority, string Reference, string NativeKey, long Revision,
    string Edition, string Siren, string Name, string Sha256, DateTime? Publication,
    DateTime? ClosingDate, string? Precision, string? DepositType)
{
    internal bool Identified => !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(Reference)
        && !string.IsNullOrWhiteSpace(Siren) && !string.IsNullOrWhiteSpace(Edition)
        && !string.IsNullOrWhiteSpace(Sha256);
}

internal sealed class FilingNoticeDecision
{
    private readonly HashSet<long> _disputed = [];
    private readonly HashSet<long> _copies = [];

    internal (bool Disputed, bool Copy) Status(Claim claim) =>
        (_disputed.Contains(claim.Id), !_disputed.Contains(claim.Id) && _copies.Contains(claim.Id));

    internal FilingNoticeDecision(Claim[] editions)
    {
        var reservations = new List<(Claim Current, Claim Reading)>();
        var replaced = new HashSet<(string Notice, FilingAssertion Assertion)>();
        foreach (var record in editions.GroupBy(e => (e.Source, e.RecordKey)))
        {
            var current = record.SingleOrDefault(e => e.Latest);
            if (current is null)
                continue;

            // A higher native revision also supersedes verified copies of
            // the previous assertion. Repeated legacy receipts do not.
            foreach (var earlier in record.Where(e => e.Revision < current.Revision))
                if (earlier.Notice is { } notice && earlier.Assertion is { Identified: true } prior)
                    replaced.Add((notice, prior));

            if (current.Revoked && current.DocumentAvailable)
                continue;
            // Neither silence nor a withdrawn edition releases a prior claim.
            if (current.Available && current.Fingerprint is not null)
                reservations.Add((current, current));
            else
            {
                // A withdrawal reserves each notice, not every superseded
                // revision of that same notice against its current copy.
                foreach (var notice in record.Where(e => e.Fingerprint is not null).GroupBy(e => e.Notice))
                {
                    var revision = notice.Max(e => e.Revision);
                    reservations.AddRange(notice.Where(e => e.Revision == revision).Select(e => (current, e)));
                }
            }
        }

        foreach (var notice in reservations.GroupBy(pair => pair.Reading.Notice!))
        {
            var pending = new List<(Claim Current, Claim Reading)>();
            foreach (var pair in notice)
            {
                // Losing access to a superseded copy cannot make it a challenger again.
                if (pair.Current.Id == pair.Reading.Id
                    && pair.Reading.Assertion is { } claim && replaced.Contains((notice.Key, claim)))
                    _copies.Add(pair.Current.Id);
                else
                    pending.Add(pair);
            }
            Compare(pending);
        }
    }

    private void Compare(List<(Claim Current, Claim Reading)> reservations)
    {
        var holders = reservations.Select(pair => pair.Current).DistinctBy(e => e.Id).ToArray();
        if (holders.Length < 2)
            return;

        var assertion = reservations[0].Reading.Assertion;
        if (assertion is not { Identified: true } || reservations.Any(pair => pair.Reading.Assertion != assertion))
        {
            _disputed.UnionWith(holders.Select(e => e.Id));
            return;
        }

        // Do not displace a published citation with a pending receipt.
        // Source is only a stable tie-break between interchangeable copies.
        var copies = holders.Where(e => e.Available && e.Notice == reservations[0].Reading.Notice)
            .OrderByDescending(e => e.Projected).ThenByDescending(e => e.Original)
            .ThenBy(e => e.Source, StringComparer.Ordinal).Skip(1);
        _copies.UnionWith(copies.Select(e => e.Id));
    }
}
