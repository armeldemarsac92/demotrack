using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityCandidateAudit(NpgsqlDataSource dataSource)
{
    internal sealed record AuditResult(int Reviewed, int Candidates, int Overflow, bool HasMore);
    internal const int RuleVersion = 3;
    internal sealed record Candidate(Guid MemberId, long MemberObservationId, Guid RepresentativeId, string MatchKind);
    internal sealed record Review(Guid Id, long? ObservationId, long Bucket, string Outcome, Candidate[] Candidates, bool PublicOverflow = false);

    // Review public source identities even when a person has no attested office.
    // A name match is only a lead. Existing public proofs can group those leads.
    public async Task<AuditResult> AuditAsync(CancellationToken token, int limit = 500, bool scheduled = false)
    {
        if (limit is < 1 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.audit");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var repository = new IdentityAuditRepository(connection, transaction, token);

        var cursor = await repository.LockCursorAsync(scheduled);
        if (cursor is null)
            return new AuditResult(0, 0, 0, false);
        var (after, bucket, previous, recent) = cursor;
        // Remember the inputs seen at the start of the sweep. If the journal catches
        // up during pagination, a second sweep covers entries before the cursor.
        var inputs = after.HasValue ? previous : await repository.ReviewInputsAsync();
        if (scheduled && after is null && recent && previous == inputs)
            return new AuditResult(0, 0, 0, false);

        var page = await repository.ReadPageAsync(after, bucket, limit + 1);
        var subjects = page.Take(limit).ToArray();
        var reviews = await CompareAsync(repository, subjects);
        await repository.SaveAsync(reviews);
        var hasMore = page.Length > limit;
        await repository.SaveCursorAsync(inputs, hasMore ? reviews[^1].Id : null, hasMore ? reviews[^1].Bucket : null);
        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.identity.reviewed", reviews.Length);
        return new AuditResult(reviews.Length, reviews.Count(r => r.Outcome == "candidate"),
            reviews.Count(r => r.Outcome == "overflow"), hasMore);
    }

    private static async Task<Review[]> CompareAsync(IdentityAuditRepository repository, IdentityAuditRepository.Subject[] subjects)
    {
        var names = subjects.Select(person => person.Name).OfType<string>().Distinct().ToArray();
        var spellings = await repository.SpellingsAsync(names);
        var comparisons = spellings.SelectMany(entry => entry.Alternatives.Cast<string>()
                .Select(label => (entry.Name, Label: label, Kind: PersonNameComparison.Compare(entry.Name, label))))
            .Where(pair => pair.Kind is not null).ToArray();

        var members = (await repository.MembersAsync(comparisons.Select(pair => pair.Label).Distinct().ToArray())).ToArray();
        var byId = members.ToDictionary(member => member.Id);
        var byName = members.ToLookup(member => member.Name);
        var targets = comparisons.SelectMany(pair => byName[pair.Label].Select(member =>
            (pair.Name, Match: new Candidate(member.Id, member.ObservationId, member.RepresentativeId, pair.Kind!))))
            .ToLookup(pair => pair.Name, pair => pair.Match);

        var reviews = subjects.Select(subject =>
        {
            if (!byId.TryGetValue(subject.Id, out var self))
                return new Review(subject.Id, null, subject.Bucket, "inactive", []);

            var candidates = targets[self.Name]
                .Where(hit => hit.RepresentativeId != self.RepresentativeId && self.CanMatch(byId[hit.MemberId]))
                .OrderByDescending(hit => hit.MemberId == hit.RepresentativeId)
                .ThenByDescending(hit => hit.MatchKind == "normalized")
                .ThenBy(hit => hit.RepresentativeId).ThenBy(hit => hit.MemberId)
                .DistinctBy(hit => hit.RepresentativeId)
                .ToArray();
            var outcome = candidates.Length switch { 0 => "waiting", > 20 => "overflow", _ => "candidate" };
            return new Review(subject.Id, self.ObservationId, subject.Bucket, outcome, candidates);
        }).ToArray();

        // Keep the internal sample, including operator exclusions. Count
        // direct public witnesses first so a hidden match never consumes
        // a place in a complete list of at most twenty people.
        var visible = await repository.VisiblePairsAsync(reviews);
        for (var index = 0; index < reviews.Length; index++)
        {
            var review = reviews[index];
            if (review.Outcome != "overflow")
                continue;
            bool IsVisible(Candidate hit) => visible.Contains((review.Id, hit.MemberId));
            var sample = review.Candidates.OrderByDescending(IsVisible).Take(21).ToArray();
            reviews[index] = review with { Candidates = sample, PublicOverflow = sample.All(IsVisible) };
        }
        return reviews;
    }
}
