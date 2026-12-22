using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class FilingNoticeReview(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private readonly FilingNoticeRepository _notices = new(db, tx, token);

    internal static byte[]? Fingerprint(string? reference) => reference is null ? null :
        SHA256.HashData(Encoding.UTF8.GetBytes(reference.ToUpperInvariant()));

    internal Task LockAsync() => _notices.LockAsync();

    internal async Task RestoreAsync()
    {
        foreach (var legacy in await _notices.LegacyReferencesAsync())
            if (legacy.References is [var notice] && Fingerprint(notice) is { } fingerprint)
                await _notices.RestoreAsync(legacy.Id, fingerprint);

        await RecheckAsync(null, null, [], "rebuild_repair");
    }

    internal async Task RecheckSourceAsync(string source, string origin)
    {
        if (!await _notices.HasFilingsAsync(source))
            return;

        await LockAsync();
        await RecheckAsync(source, null, [], origin);
    }

    internal async Task RecheckAsync(string? source, string? key, HashSet<Guid> changed, string origin)
    {
        var editions = (await _notices.ClaimsAsync(source, key)).ToArray();
        var disputed = DisputedEditions(editions);
        foreach (var group in editions.Where(e => e.Latest && e.Disputed != disputed.Contains(e.Id))
            .GroupBy(e => disputed.Contains(e.Id)))
        {
            await _notices.SetDisputedAsync(group.Select(claim => claim.Id).ToArray(), group.Key);
            changed.UnionWith(group.Select(claim => claim.BatchId).OfType<Guid>());
        }

        // Revise the published side in the same commit, even if the second
        // claim has no event of its own. Do not replay unrelated receipts.
        if (changed.Count == 0)
            return;
        var batches = changed.ToArray();
        await new FilingIdentityProjection(db, tx, token).RefreshAsync(batches);
        await new RegisterIdentities(db, tx, token).RefreshAsync(new ProjectionChange(batches), origin);
        await new LegalUnitProjection(db, tx, token).RecheckFilingsAsync(batches);
    }

    private static HashSet<long> DisputedEditions(FilingNoticeRepository.Claim[] editions)
    {
        var holders = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        foreach (var record in editions.GroupBy(e => (e.Source, e.RecordKey)))
        {
            var current = record.SingleOrDefault(e => e.Latest);
            if (current is null || current.Revoked && current.DocumentAvailable)
                continue;

            // An admissible correction can identify a different notice.
            // Neither silence nor a withdrawn edition releases a prior claim.
            IEnumerable<FilingNoticeRepository.Claim> claims =
                current.DocumentAvailable && current.EvidenceAvailable && current.Fingerprint is not null
                    ? [current] : record;
            foreach (var claim in claims)
            {
                if (claim.Fingerprint is null)
                    continue;

                var notice = Convert.ToHexString(claim.Fingerprint);
                if (!holders.TryGetValue(notice, out var ids))
                    holders.Add(notice, ids = []);
                ids.Add(current.Id);
            }
        }
        return holders.Values.Where(ids => ids.Count > 1).SelectMany(ids => ids).ToHashSet();
    }
}
