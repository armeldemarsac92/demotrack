using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class CorporateMandateProjection(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private readonly CorporateMandateRepository _repository = new(db, tx, token);
    private readonly LegalUnitRequestRepository _requests = new(db, tx, token);

    internal async Task AdmittedAsync(Guid admission, Guid? previous)
    {
        var input = await _repository.AdmissionAsync(admission, previous);
        if (!input.HasManagement && input.PositionKey is null)
            return;

        await _repository.DisableJitAsync();
        await _repository.LockAsync();
        if (input.HasManagement)
            await RefreshRequestsAsync();

        await RefreshProofsAsync(input.PositionKey, requestRegistry: true);
    }

    internal async Task RecheckRegistrationsAsync(string[] numbers)
    {
        if (await _repository.HasBindingsAsync(numbers))
            await RefreshOrganizationsAsync(null, numbers);
    }

    internal async Task WithdrawnAsync()
    {
        await _repository.LockAsync();
        await RefreshProofsAsync(null, requestRegistry: false);
    }

    private async Task RefreshProofsAsync(string? positionKey, bool requestRegistry)
    {
        // Historical checks are also dependencies. A new negative answer or
        // declaration can retire a number sponsored by a previous edition.
        var numbers = await _repository.CheckedNumbersAsync(positionKey);
        if (numbers.Length == 0)
            return;

        await _requests.InvalidateAsync(numbers, []);

        if (requestRegistry)
        {
            await new LegalUnitSupportRepository(db, tx, token).RefreshAsync(numbers);
            await _requests.RequestTargetsAsync(numbers);
        }

        await RefreshOrganizationsAsync(positionKey, null);
    }

    private async Task RefreshOrganizationsAsync(string? positionKey, string[]? numbers)
    {
        var evidence = await _repository.CurrentOrganizationsAsync(positionKey, numbers);
        var previous = await _repository.StoredOrganizationsAsync(positionKey, numbers);
        var obsolete = previous.Select(row => row.PositionKey)
            .Except(evidence.Select(row => row.PositionKey), StringComparer.Ordinal).ToArray();
        if (obsolete.Length != 0)
            await _repository.RemoveOrganizationsAsync(obsolete);
        var changes = evidence.Except(previous).ToArray();
        if (changes.Length != 0)
            await _repository.SaveOrganizationsAsync(changes);
    }

    private async Task RefreshRequestsAsync()
    {
        var now = await _repository.NowAsync();
        var eligible = (await _repository.EligibleRequestsAsync()).ToDictionary(row => row.PositionKey, StringComparer.Ordinal);
        if (eligible.Count != 0)
            await _repository.InsertRequestsAsync(eligible.Values.ToArray(), now);
        var existing = await _repository.LockRequestsAsync();
        var retired = existing.Where(row => row.Outcome != "withdrawn" && !eligible.ContainsKey(row.PositionKey))
            .Select(row => row.PositionKey).ToArray();
        if (retired.Length != 0)
            await _repository.RetireRequestsAsync(retired);

        var cooldown = await _repository.CooldownAsync();
        var updates = existing.Where(row => eligible.TryGetValue(row.PositionKey, out var input) && Changed(row, input))
            .Select(row => Renew(row, eligible[row.PositionKey], now, cooldown)).ToArray();
        if (updates.Length != 0)
            await _repository.UpdateRequestsAsync(updates);
    }

    private static bool Changed(Request existing, Eligible input) =>
        existing.EventId != input.EventId || !SameFingerprint(existing, input) || existing.Outcome == "withdrawn" ||
        existing.NextAttemptAt is null && Retry(existing.Outcome);

    private static bool SameFingerprint(Request existing, Eligible input) =>
        existing.Fingerprint == input.Fingerprint;

    private static bool Retry(string? outcome) => outcome is "retry" or "rate-limited" or "history-incomplete";

    private static Renewal Renew(Request existing, Eligible input, DateTime now, DateTime? cooldown)
    {
        // Old rows without a fingerprint were tied to their input revision.
        // An identical documentary input retains its lease and attempt count.
        var same = existing.Outcome != "withdrawn" && (SameFingerprint(existing, input) ||
            existing.Fingerprint is null && existing.Revision == input.Revision);
        if (!same)
            return new(input, null, null, 0, now, null);

        var next = existing.NextAttemptAt;
        if (next is null && Retry(existing.Outcome))
        {
            var tomorrow = now.AddHours(24);
            next = cooldown > tomorrow ? cooldown : tomorrow;
        }

        return new(input, existing.LeaseToken, existing.LeaseExpiresAt,
            existing.NextAttemptAt is null ? 0 : existing.Attempts, next, existing.Outcome);
    }

    internal sealed record Admission(bool HasManagement, string? PositionKey);
    internal sealed record Organization(long PositionObservationId, string PositionKey, Guid MandateBatchId,
        string Siren, Guid LegalUnitId, long LegalUnitObservationId);
    internal sealed record Eligible(string PositionKey, Guid EventId, long Revision, string Fingerprint);
    internal sealed record Request(string PositionKey, Guid? EventId, long Revision, string? Fingerprint,
        Guid? LeaseToken, DateTime? LeaseExpiresAt, int Attempts, DateTime? NextAttemptAt, string? Outcome);
    internal sealed record Renewal(Eligible Input, Guid? LeaseToken, DateTime? LeaseExpiresAt,
        int Attempts, DateTime? NextAttemptAt, string? Outcome);
}
