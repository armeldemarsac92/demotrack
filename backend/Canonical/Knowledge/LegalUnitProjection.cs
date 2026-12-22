using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class LegalUnitProjection(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    private readonly LegalUnitProjectionRepository _repository = new(connection, transaction, token);
    private readonly LegalUnitRequestRepository _requests = new(connection, transaction, token);

    // A buyer restriction can remove the holder's only publication right.
    // Recheck on admission, including when a restriction has just been lifted.
    internal async Task RecheckBuyerAsync(string siren)
    {
        var holders = await _repository.HolderKeysAsync([siren]);
        await new LegalUnitSupportRepository(connection, transaction, token).RefreshAsync(holders);
    }

    internal async Task RecheckFilingsAsync(Guid[] batches)
    {
        var inputs = await _repository.InputsAsync(batches, null, null, registry: false, admitted: null);
        var numbers = inputs.Select(input => input.Siren).Distinct().ToArray();
        if (numbers.Length == 0)
            return;

        await _repository.LockAsync();
        await _requests.InvalidateAsync(numbers, []);
        await _requests.RequestTargetsAsync(numbers);
    }

    internal async Task BackfillAsync()
    {
        var keys = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT siren FROM ingestion.organization_siren_claim
            UNION SELECT siren FROM ingestion.biography_organization_attestation
            UNION SELECT reference_id FROM knowledge.identity_candidate WHERE method IN (@unit, @council) AND state <> 'superseded'
            UNION SELECT reference_id FROM knowledge.regional_council_identifier_proof
            UNION SELECT siren FROM knowledge.organization_registration
            """, new { unit = RegisterIdentities.LegalUnit, council = RegisterIdentities.Council }, transaction, cancellationToken: token))).ToArray();
        await new RegisterIdentities(connection, transaction, token).RecheckAsync(keys, "rebuild_repair");

        var numbers = keys.Where(BusinessNumbers.IsSiren).ToArray();
        if (numbers.Length == 0)
            return;
        await _repository.LockAsync();
        await RefreshRegistrationsAsync(numbers);
    }

    internal async Task RefreshAsync(Guid[] batches, Guid? admitted, string? scope = null, string? key = null)
    {
        // The journal and its follow-ups must commit with this projection. Keep
        // their lock order, including when replaying an already scheduled event.
        var registry = admitted is { } admission && await _requests.ScheduleRegistryAsync(admission);
        var inputs = await _repository.InputsAsync(batches, scope, key, registry, admitted);
        var affected = inputs.Select(input => input.Siren).ToHashSet(StringComparer.Ordinal);
        var contracts = await _repository.HasContractsAsync(batches);
        // Indirect sponsors can move between editions without asserting an identity.
        // Refresh both lost and newly attached supports after the edition switch.
        if (scope is null && (contracts || await _repository.HasIndirectSponsorsAsync(batches)))
            await new LegalUnitSupportRepository(connection, transaction, token).RefreshAsync();
        if (affected.Count == 0 && !contracts)
            return;

        await _repository.LockAsync();
        if (affected.Count != 0)
            await RefreshRegistrationsAsync(affected.ToArray());

        if (admitted is null && scope is null)
            return;

        var units = inputs.Where(input => input.Outcome is not null).ToArray();
        if (!registry && units.Length != 0)
            await _requests.RecheckCareersAsync(units.Select(unit => unit.Siren).Distinct().ToArray());

        // Contract parties supply a reason to consult the register. A changed
        // buyer's restriction also changes which holders can supply that reason.
        string[] holders = [];
        if (contracts)
            affected.UnionWith(await _repository.ContractKeysAsync(batches, admitted, scope is not null));
        else if (admitted is not null)
        {
            var restricted = units.Where(unit => unit.Outcome is "restricted" or "outside-scope")
                .Select(unit => unit.Siren).Distinct().ToArray();
            if (restricted.Length != 0)
                holders = await _repository.HolderKeysAsync(restricted);
            affected.UnionWith(holders);
        }

        if (affected.Count != 0)
        {
            string[] withdrawnUnits = scope is null ? [] : units.Select(unit => unit.Siren).Distinct().ToArray();
            await _requests.InvalidateAsync(affected.ToArray(), withdrawnUnits);
        }
        if (admitted is not null && !registry)
            await _requests.RequestAsync(holders.Length == 0 ? admitted : null, holders.Length == 0 ? null : holders);
    }

    private async Task RefreshRegistrationsAsync(string[] keys)
    {
        var services = await _repository.ServicesAsync(keys);
        Unit[] units = services.Length == 0 ? [] : await _repository.UnitsAsync(services.Select(s => s.Siren).Distinct().ToArray());
        var bySiren = units.Distinct().ToLookup(u => u.Siren);
        var registrations = new List<Registration>();
        foreach (var group in services.Distinct().GroupBy(service => service.EntityId))
        {
            if (group.ToArray() is [var service] && bySiren[service.Siren].ToArray() is [var unit] && service.IndependentOf(unit))
                registrations.Add(new Registration(service, unit));
        }

        var previous = await _repository.PreviousAsync(keys);
        var obsolete = previous.Except(registrations.Select(item => item.Service.EntityId)).ToArray();
        await _repository.SaveAsync(obsolete, registrations.ToArray());
    }

    internal sealed record Input(string Siren, string? Outcome);
    internal sealed record Unit(Guid EntityId, long ObservationId, string Siren, string Sha256, string Url)
    {
        internal AttestationOrigin? Origin { get; init; }
    }
    internal sealed record Service(Guid EntityId, long ObservationId, string Siren, string Sha256, string Url,
        string Source, string SourceEntityId)
    {
        internal AttestationOrigin? Origin { get; init; }

        internal bool IndependentOf(Unit unit) => EntityId != unit.EntityId && ObservationId != unit.ObservationId &&
            AttestationOrigin.Independent([Origin, unit.Origin]) &&
            !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(unit.Url) && Url != unit.Url && Sha256 != unit.Sha256;
    }
    internal sealed record Registration(Service Service, Unit Unit);
}
