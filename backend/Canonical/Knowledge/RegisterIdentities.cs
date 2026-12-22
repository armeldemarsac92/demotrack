using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class RegisterIdentities(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal const string Person = "exact_provider_id";
    internal const string Organization = "official_organization_registration";
    internal const string Council = "exact_regional_council";
    internal const string LegalUnit = "exact_legal_unit_siren";
    internal const string Presence = "organization_presence";
    internal static readonly string[] RegistryMethods = [Person, Organization, Council, LegalUnit];
    internal static readonly string[] Methods = [.. RegistryMethods, Presence];

    private readonly RegistrationRepository _registrations = new(db, tx, token);

    internal async Task RecheckExistingPresenceAsync()
    {
        var keys = await _registrations.ActivePresenceKeysAsync();
        if (keys.Length == 0)
            return;

        await RecheckAsync(keys, "rebuild_repair");
        await new IdentityReviewSession(db, tx, token).RecheckDependentsAsync("rebuild_repair");
    }

    internal async Task RefreshAsync(ProjectionChange change, string origin) =>
        await RecheckAsync(await _registrations.ChangedKeysAsync(change), origin);

    internal async Task RecheckAsync(string[] keys, string origin)
    {
        if (keys.Length == 0)
            return;

        var related = await _registrations.LockAndExpandAsync(keys);
        var previous = await _registrations.PreviousAsync(related);
        var witnesses = await _registrations.WitnessesAsync(related);
        var numbers = related.Where(BusinessNumbers.IsSiren).ToArray();
        var units = new LegalUnitRegistry(db, tx, token);
        var registry = numbers.Length == 0 ? [] : await units.RefreshAsync(numbers);
        var proposals = Match(witnesses.Concat(registry)).ToList();

        // Each register is evaluated on its own evidence first. A record
        // cannot be both an alias and a representative across registers.
        var directions = new IdentityDirections(proposals.Where(p => p.Decision.State == "confirmed")
            .Select(p => (p.Decision.ClaimantId, p.Decision.SubjectId)).ToHashSet());
        var repository = new IdentityDecisionRepository(db, tx);
        var anchors = new HashSet<(Guid Root, Guid Alias)>();
        foreach (var method in RegistryMethods)
        {
            var decisions = proposals.Where(item => item.Method == method).Select(item => item.Decision)
                .Select(d => directions.Conflicts(d.ClaimantId, d.SubjectId) ? d with { State = "ambiguous" } : d)
                .ToArray();
            if (method == LegalUnit && numbers.Length != 0)
                anchors.UnionWith(await new LegalUnitProfiles(db, tx, token).RefreshAsync(numbers, decisions));
            else if (method != Person)
                anchors.UnionWith(decisions.Where(d => d.State == "confirmed").Select(d => (d.ClaimantId, d.SubjectId)));
            await SaveAsync(method, decisions);
        }

        // A contact may extend an existing profile, never change the direction
        // or the eligibility of a stronger registration.
        var registrations = new IdentityDirections(anchors);
        var contacts = await _registrations.ContactsAsync(related, registrations);
        await SaveAsync(Presence, OrganizationPresenceResolution.Resolve(contacts, registrations));

        async Task SaveAsync(string method, IdentityDecision[] decisions)
        {
            var observations = previous.Where(item => item.Method == method).Select(item => item.Observation)
                .Concat(decisions.Select(d => d.ClaimObservationId)).Distinct().ToArray();
            if (observations.Length > 0)
                await repository.SaveAsync(method, observations, decisions, origin, token);
        }
    }

    private static IEnumerable<(string Method, IdentityDecision Decision)> Match(IEnumerable<Witness> witnesses)
    {
        foreach (var group in witnesses.GroupBy(w => (w.Method, w.Authority, w.Identifier)))
        {
            var primary = group.Where(w => w.IsPrimary).ToArray();
            var copies = group.Where(w => !w.IsPrimary).ToArray();
            foreach (var anchor in primary)
            {
                var peers = copies.Where(anchor.CanCompare).ToList();
                var contested = anchor.Method == Council
                    ? AttestationOrigin.Contested(peers.Select(p => (p.EntityId, p.Origin!)))
                    : [];
                foreach (var peer in peers)
                {
                    // A council code describes a territory. Two bodies
                    // claiming it in one authority's records compete. A
                    // transcription of an official entry instead adduces
                    // another witness of the very same organization.
                    var unique = anchor.Method switch
                    {
                        Council => peer.Origin is { } origin && !contested.Contains(origin),
                        Person => copies.Length == 1,
                        _ => true
                    };
                    var confirmed = unique && !anchor.Contested && primary.Length == 1 && anchor.OrganizationKind == peer.OrganizationKind
                        && anchor.DocumentSha256 != peer.DocumentSha256;
                    yield return (anchor.Method, new IdentityDecision(anchor.EntityId, peer.EntityId, anchor.ObservationId,
                        peer.ObservationId, anchor.ReferenceId, confirmed ? "confirmed" : "ambiguous", peer.Scope));
                }
            }
        }
    }

    internal sealed record Witness(Guid EntityId, long ObservationId, string Authority, string Identifier,
        bool IsPrimary, string ReferenceId, string DocumentSha256, string? OrganizationKind, string Method,
        string? Producer, string? Url)
    {
        internal bool Contested { get; init; }
        internal AttestationOrigin? Origin { get; init; }
        internal IReadOnlyList<OrganizationAttestation> SupportingAttestations { get; init; } = [];

        public string? Scope => Method switch
        {
            Council => Origin?.Authority.Trim(),
            Organization => EntityId.ToString("D"),
            _ => null
        };

        public bool CanCompare(Witness peer) => EntityId != peer.EntityId && (Method switch
        {
            Council => IndependentDocument(peer) && AttestationOrigin.Independent([Origin, peer.Origin]),
            LegalUnit => ObservationId != peer.ObservationId && IndependentDocument(peer) &&
                (AttestationOrigin.Independent([Origin, peer.Origin]) || peer.SupportingAttestations.Any(attestation =>
                    attestation.Origins.Any(origin => AttestationOrigin.Independent([Origin, origin])) &&
                    attestation.Documents.All(doc => doc.Sha256 != DocumentSha256 && doc.Url != Url))),
            _ => true
        });

        private bool IndependentDocument(Witness peer) => DocumentSha256 != peer.DocumentSha256 && Url != peer.Url &&
            !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(peer.Url);
    }

    internal sealed record OrganizationAttestation(AttestationOrigin[] Origins, (string Sha256, string Url)[] Documents);
}
