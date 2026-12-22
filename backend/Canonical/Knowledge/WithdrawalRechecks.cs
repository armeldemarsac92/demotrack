using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class WithdrawalRechecks(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private readonly WithdrawalRecheckRepository _repository = new(db, tx, token);
    private HashSet<WithdrawalKey> _previous = [];

    // Several admissions can share a transaction. The withdrawal effects are
    // due only for keys inserted by this operation, including derived keys.
    internal async Task RememberAsync() => _previous = (await _repository.ChangesAsync()).ToHashSet();

    internal async Task<WithdrawalKey[]> ExpandKeysAsync()
    {
        var removals = (await _repository.ChangesAsync()).Except(_previous).ToArray();
        // A derived document key may in turn have its own withdrawal aliases.
        var noticeKeys = new CorporateMandateWithdrawalKeys(db, tx, token);
        while (await noticeKeys.ExpandAsync(removals))
            removals = (await _repository.ChangesAsync()).Except(_previous).ToArray();
        return removals;
    }

    internal async Task RefreshAsync(ProjectionChange? requested = null)
    {
        // Expand notice versions before discovering all affected editions.
        var removals = await ExpandKeysAsync();
        var register = new RegisterIdentities(db, tx, token);
        if (removals.Length == 0)
        {
            // Explicit withdrawal replays still re-examine the register.
            if (requested is not null)
                await register.RefreshAsync(requested, "withdrawal");
            return;
        }

        await _repository.DisableJitAsync();
        var affected = (await _repository.AffectedBatchesAsync(removals))
            .Select(i => (i.BatchId, Scope: i.IsArchive ? "document" : i.Scope, i.Key)).ToHashSet();
        await new FilingIdentityProjection(db, tx, token).RefreshAsync(affected.Select(i => i.BatchId).Distinct().ToArray());
        var biographies = (await _repository.AffectedBiographiesAsync(removals)).ToArray();
        var change = requested ?? ProjectionChange.Anchors;
        if (biographies.Length == 0)
            await register.RefreshAsync(change, "withdrawal");
        else
        {
            var keys = await new RegistrationRepository(db, tx, token).ChangedKeysAsync(change);
            var organizations = biographies.Select(i => i.OrganizationObservationId).Distinct().ToArray();
            var indirect = await _repository.BiographyRegistrationKeysAsync(organizations);
            await register.RecheckAsync(keys.Union(indirect).ToArray(), "withdrawal");
        }

        var legalUnits = new LegalUnitProjection(db, tx, token);
        foreach (var group in affected.GroupBy(i => (i.Scope, i.Key))
            .OrderBy(g => g.Key.Scope, StringComparer.Ordinal).ThenBy(g => g.Key.Key, StringComparer.Ordinal))
        {
            var batches = group.Select(i => i.BatchId).Order().ToArray();
            await legalUnits.RefreshAsync(batches, null, group.Key.Scope, group.Key.Key);
            await IdentityProjection.ReconcileMandatesAsync(db, tx, batches, group.Key.Scope, group.Key.Key, token);
        }

        // The episode's organization can lose its own independent proof even
        // when the original withdrawal addresses another publisher or holder.
        foreach (var group in biographies
            .Where(i => !affected.Contains((i.BatchId, "observation", i.Key)))
            .GroupBy(i => i.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
            await legalUnits.RefreshAsync(group.Select(i => i.BatchId).Distinct().Order().ToArray(), null, "observation", group.Key);

        if (removals.Any(CorporateMandateWithdrawalKeys.AffectsMandates))
            await new CorporateMandateProjection(db, tx, token).WithdrawnAsync();

        // A withdrawal can target a document several steps removed from the
        // sponsor (a buyer, an attachment, a notice or a retained alias).
        await new LegalUnitSupportRepository(db, tx, token).RefreshAsync();
    }
}
