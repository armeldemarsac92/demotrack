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

    internal async Task RecheckDeliveryAsync(string source, Guid batch, string origin)
    {
        await LockAsync();
        foreach (var key in await _notices.SharedKeysAsync(batch))
            await RecheckAsync(source, key, [], origin);
    }

    internal async Task RecheckAsync(string? source, string? key, HashSet<Guid> changed, string origin)
    {
        var editions = (await _notices.ClaimsAsync(source, key)).ToArray();
        var decision = new FilingNoticeDecision(editions);
        foreach (var group in editions.Where(e => e.Latest && (e.Disputed, e.Copy) != decision.Status(e))
            .GroupBy(decision.Status))
        {
            await _notices.SetStatusAsync(group.Select(claim => claim.Id).ToArray(), group.Key.Disputed, group.Key.Copy);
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
}
