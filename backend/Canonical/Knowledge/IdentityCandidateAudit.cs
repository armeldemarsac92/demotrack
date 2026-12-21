using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityCandidateAudit(NpgsqlDataSource dataSource)
{
    internal sealed record AuditResult(int Reviewed, int Candidates, int Overflow, bool HasMore);
    internal sealed record Candidate(Guid? MemberId, long? MemberObservationId, Guid? RepresentativeId);
    internal sealed record Review(Guid Id, long? ObservationId, long Bucket, string Outcome, Candidate[] Candidates);

    // Review public source identities even when a person has no attested office.
    // A name match is only a lead. Existing public proofs can group those leads.
    public async Task<AuditResult> AuditAsync(CancellationToken token, int limit = 500, bool scheduled = false)
    {
        if (limit is < 1 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.audit");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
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

        var rows = (await repository.ReadPageAsync(after, bucket, limit + 1)).GroupBy(row => row.Id).ToArray();
        var reviews = rows.Take(limit).Select(group =>
        {
            var head = group.First();
            var candidates = group.Where(row => row.MemberId.HasValue)
                .Select(row => new Candidate(row.MemberId, row.MemberObservationId, row.RepresentativeId)).ToArray();
            var outcome = head.ObservationId is null ? "inactive" : candidates.Length switch
            {
                0 => "waiting",
                21 => "overflow",
                _ => "candidate"
            };
            return new Review(head.Id, head.ObservationId, head.Bucket, outcome, candidates);
        }).ToArray();
        await repository.SaveAsync(reviews);
        var hasMore = rows.Length > limit;
        await repository.SaveCursorAsync(inputs, hasMore ? reviews[^1].Id : null, hasMore ? reviews[^1].Bucket : null);
        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.identity.reviewed", reviews.Length);
        return new AuditResult(reviews.Length, reviews.Count(r => r.Outcome == "candidate"),
            reviews.Count(r => r.Outcome == "overflow"), hasMore);
    }
}
