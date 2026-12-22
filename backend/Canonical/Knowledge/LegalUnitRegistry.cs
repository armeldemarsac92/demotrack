using Npgsql;
using static Demotrack.Canonical.Knowledge.RegisterIdentities;

namespace Demotrack.Canonical.Knowledge;

// A service carries a registration, never an identity claim on its parent.
// An unchecked register can prevent a match but cannot establish one.
internal sealed class LegalUnitRegistry(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private readonly LegalUnitRegistryRepository _repository = new(db, tx, token);

    internal async Task<Witness[]> RefreshAsync(string[] numbers)
    {
        var employers = await RefreshEmployersAsync(numbers);
        var entries = await _repository.EntriesAsync(numbers);
        var claims = entries.Where(item => item.Purpose is "register" or "candidate").ToLookup(item => item.Siren);
        var selected = new List<Entry>();
        var witnesses = new List<Witness>();
        foreach (var group in claims)
        {
            var unique = group.Count() == 1;
            foreach (var item in group.Where(item => item.Purpose == "register"))
            {
                if (unique && item.Origin is { IsDirect: true })
                    selected.Add(item);
                if (item.Addressable)
                    witnesses.Add(item.Witness(true) with { Contested = !unique });
            }
        }
        await _repository.SelectAsync(numbers, selected);
        await new LobbyingClientRelations(db, tx, token).RefreshAsync(numbers);
        await new LegalUnitSupportRepository(db, tx, token).RefreshAsync(numbers);
        await new CorporateMandateProjection(db, tx, token).RecheckRegistrationsAsync(numbers);
        foreach (var item in entries)
            if (item.Purpose == "identity" && claims.Contains(item.Siren) && item.Addressable)
                witnesses.Add(item.Witness(false) with
                {
                    SupportingAttestations = employers.GetValueOrDefault(item.ObservationId) ?? []
                });

        return witnesses.ToArray();
    }

    private async Task<Dictionary<long, OrganizationAttestation[]>> RefreshEmployersAsync(string[] numbers)
    {
        var evidence = await _repository.EmployerEvidenceAsync(numbers);
        var selected = new List<Employer>();
        var attestations = new Dictionary<long, OrganizationAttestation[]>();
        foreach (var group in evidence.GroupBy(row => row.ObservationId))
        {
            if (group.Select(row => row.Siren).Distinct().ToArray() is not [var siren] || !BusinessNumbers.IsSiren(siren))
                continue;
            var org = group.First();
            if (org.InvalidSiret != true && BusinessNumbers.Consistent(org.Identifiers, siren))
            {
                selected.Add(org);
                attestations.Add(org.ObservationId, group.GroupBy(row => row.RoleId).Select(pieces => new OrganizationAttestation(
                    pieces.Select(piece => piece.Origin).OfType<AttestationOrigin>().ToArray(),
                    pieces.Select(piece => (piece.Sha256, piece.Url)).ToArray())).ToArray());
            }
        }

        await _repository.SaveEmployersAsync(numbers, selected);
        return attestations;
    }

    internal sealed record Employer
    {
        public required long ObservationId { get; init; }
        public required string Siren { get; init; }
        public required string[] Identifiers { get; init; }
        public required bool? InvalidSiret { get; init; }
        public required long RoleId { get; init; }
        public required string Sha256 { get; init; }
        public required string Url { get; init; }
        internal AttestationOrigin? Origin { get; init; }
    }

    internal sealed record Entry(Guid EntityId, long ObservationId, string Siren, string Purpose,
        string Producer, string Sha256, string Url, string Source, long Revision, string ObservationKey)
    {
        internal bool Addressable => Revision > 0 && ObservationReference.CanEncode(Source, ObservationKey);
        internal AttestationOrigin? Origin { get; init; }
        internal Witness Witness(bool primary) => new(EntityId, ObservationId, "insee:sirene", Siren, primary, Siren,
            Sha256, "legal_unit", LegalUnit, Producer, Url)
        { Origin = Origin };
    }
}
