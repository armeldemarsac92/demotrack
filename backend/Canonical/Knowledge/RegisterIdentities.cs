using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class RegisterIdentities(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal const string Person = "exact_provider_id";
    internal const string Organization = "official_organization_registration";
    internal const string Council = "exact_regional_council";
    internal static readonly string[] Methods = [Person, Organization, Council];

    private readonly RegistrationRepository _registrations = new(db, tx, token);

    internal async Task RefreshAsync(ProjectionChange change, string origin) =>
        await RecheckAsync(await _registrations.ChangedKeysAsync(change), origin);

    internal async Task RecheckAsync(string[] keys, string origin)
    {
        if (keys.Length == 0)
            return;

        var related = await _registrations.LockAndExpandAsync(keys);
        var previous = await _registrations.PreviousAsync(related);
        var witnesses = await _registrations.WitnessesAsync(related);
        var proposals = Match(witnesses).ToList();

        // Each register is evaluated on its own evidence first. A record
        // cannot be both an alias and a representative across registers.
        var directions = new IdentityDirections(proposals.Where(p => p.Decision.State == "confirmed")
            .Select(p => (p.Decision.ClaimantId, p.Decision.SubjectId)).ToHashSet());
        var repository = new IdentityDecisionRepository(db, tx);
        foreach (var method in Methods)
        {
            var decisions = proposals.Where(item => item.Method == method).Select(item => item.Decision)
                .Select(d => directions.Conflicts(d.ClaimantId, d.SubjectId) ? d with { State = "ambiguous" } : d)
                .ToArray();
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
                var byPublisher = peers.ToLookup(w => w.Producer);
                foreach (var peer in peers)
                {
                    // A council code describes a territory. Two bodies
                    // claiming it in one publisher's records compete. A
                    // transcription of an official entry instead adduces
                    // another witness of the very same organization.
                    var unique = anchor.Method switch
                    {
                        Council => byPublisher[peer.Producer].All(item => item.EntityId == peer.EntityId),
                        Person => copies.Length == 1,
                        _ => true
                    };
                    var confirmed = unique && primary.Length == 1 && anchor.OrganizationKind == peer.OrganizationKind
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
        public string? Scope => Method switch
        {
            Council => Producer,
            Organization => EntityId.ToString("D"),
            _ => null
        };

        public bool CanCompare(Witness peer) =>
            EntityId != peer.EntityId && (Method != Council ||
                DocumentSha256 != peer.DocumentSha256 && Producer != peer.Producer && Url != peer.Url &&
                !string.IsNullOrWhiteSpace(Producer) && !string.IsNullOrWhiteSpace(peer.Producer) &&
                !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(peer.Url));
    }
}
