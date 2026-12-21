using System.Text.Json.Serialization;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record PersonRecord(Guid Id, long ObservationId, string? Given, string? Family,
    [property: JsonIgnore] DateTime? BirthValue, [property: JsonIgnore] string? BirthPrecision,
    string? Authority, string? Identifier, bool IsPrimary, string AssertionKind, string Producer, string Url,
    string Sha256, string Source, string ObservationKey)
{
    internal bool IsWitness => AssertionKind == "official_record" && BirthPrecision == "day" && BirthValue.HasValue
        && Given is { Length: > 1 } && Family is { Length: > 1 } && ObservationReference.CanEncode(Source, ObservationKey);

    public override string ToString() => $"Person record {ObservationId}";
}

internal static class PersonRecordResolution
{
    internal const string Method = "corroborated_person_records";

    internal static async Task RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange change,
        string operation, CancellationToken token)
    {
        var repository = new PersonRecordRepository(db, tx, token);
        if (change.Batches.Length > 0 && !await repository.AffectedAsync(change.Batches))
            return;

        // Serialise even unregistered witnesses with exclusions and changes
        // of anchor. Read decisions only after acquiring the shared lock.
        await repository.LockAsync();
        var previous = await repository.PreviousAsync();
        var ids = await repository.CandidatesAsync();
        var current = new List<IdentityDecision>();
        if (ids.Length > 0)
        {
            var links = await repository.ConfirmedAsync(ids);
            var members = ids.Concat(links.SelectMany(p => new[] { p.Root, p.Alias })).Distinct().ToArray();
            var records = await repository.RecordsAsync(members);
            current.AddRange(Resolve(records, new IdentityDirections(links), await repository.ExclusionsAsync()));
        }

        var rebuild = operation == "rebuild_repair";
        if (previous.SetEquals(current) && (!rebuild || current.Count == 0))
            return;
        var affected = previous.Concat(current).Select(d => d.ClaimObservationId).Distinct().ToArray();
        await new IdentityDecisionRepository(db, tx).SaveAsync(Method, affected, current, operation, token, rebuilding: rebuild);
    }

    // Only the two directly cited records can establish an agreement. A prior
    // confirmation can veto it, never supply a missing field by transitivity.
    internal static IEnumerable<IdentityDecision> Resolve(PersonRecord[] records, IdentityDirections anchors,
        (Guid Left, Guid Right)[] exclusions)
    {
        var families = records.ToLookup(record => anchors.Root(record.Id));
        var established = anchors.Links.Select(pair => pair.Root).ToHashSet();
        foreach (var group in records.Where(r => r.IsWitness).GroupBy(r => (r.Given, r.Family, r.BirthValue)))
        {
            var roots = group.Select(r => anchors.Root(r.Id)).ToHashSet();
            if (roots.Count < 2 || roots.Contains(null))
                continue;

            var endpoints = group.Where(r => roots.Contains(r.Id)).OrderByDescending(r => established.Contains(r.Id))
                .ThenByDescending(r => r.IsPrimary).ThenBy(r => r.Id).ToArray();
            if (endpoints.Length != roots.Count || endpoints.Count(r => established.Contains(r.Id)) > 1)
                continue;

            var evidence = roots.SelectMany(id => families[id]).ToArray();
            var first = endpoints[0];
            if (evidence.Any(r => !PersonBirthDate.Compatible(first.BirthValue, first.BirthPrecision, r.BirthValue, r.BirthPrecision)))
                continue;
            // The same registration on separate roots is still a disputed
            // copy. It cannot bypass the registration rule via a second method.
            if (evidence.Where(r => r.Authority is not null).GroupBy(r => r.Authority)
                .Any(authority => authority.Select(r => (r.Identifier, anchors.Root(r.Id))).Distinct().Skip(1).Any()))
                continue;
            var ids = evidence.Select(r => r.Id).ToHashSet();
            if (exclusions.Any(pair => ids.Contains(pair.Left) && ids.Contains(pair.Right)))
                continue;

            if (!Independent(endpoints))
                continue;
            foreach (var other in endpoints.Skip(1))
                yield return new IdentityDecision(first.Id, other.Id, first.ObservationId, other.ObservationId,
                    $"person:{other.Id:D}", "confirmed", other.Id.ToString("D"));
        }
    }

    private static bool Independent(PersonRecord[] records)
    {
        if (records.Any(r => string.IsNullOrWhiteSpace(r.Url) || string.IsNullOrWhiteSpace(r.Sha256))
            || records.Select(r => r.Url).Distinct().Count() != records.Length
            || records.Select(r => r.Sha256).Distinct().Count() != records.Length)
            return false;

        // A publisher may host several original registers. Copies do not
        // establish independence between two records from that publisher.
        foreach (var publisher in records.GroupBy(r => r.Producer, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(publisher.Key))
                return false;
            if (publisher.Count() > 1 && (publisher.Any(r => !r.IsPrimary || r.Authority is null)
                || publisher.Select(r => r.Authority).Distinct().Count() != publisher.Count()))
                return false;
        }
        return true;
    }
}
