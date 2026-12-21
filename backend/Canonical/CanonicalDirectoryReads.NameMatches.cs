using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;
using static Demotrack.Canonical.Knowledge.IdentityCandidateAudit;

namespace Demotrack.Canonical;

internal static partial class CanonicalDirectoryReads
{
    internal static async Task<IResult> NameMatchesAsync(NpgsqlDataSource dataSource, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var results = await ReadNameMatchesAsync(connection, transaction, [id], token);
        await transaction.CommitAsync(token);
        return results.TryGetValue(id, out var entry) ? Results.Ok(entry.NameMatches) : Results.NotFound();
    }

    private static async Task<Dictionary<Guid, ReviewedName>> ReadNameMatchesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] ids, CancellationToken token)
    {
        if (ids.Length == 0)
            return [];

        var rows = await connection.QueryAsync<NameReview>(new CommandDefinition("""
            SELECT entity_id AS Id, observation_id AS ObservationId, public_overflow AS PublicOverflow,
                   candidates::text AS Candidates
            FROM knowledge.identity_candidate_review
            WHERE entity_id = ANY(@ids) AND rule_version = @version AND outcome IN ('candidate', 'overflow')
            """, new { ids, version = RuleVersion }, transaction, commandTimeout: 2, cancellationToken: token));
        var reviews = rows.ToDictionary(row => row.Id, row => (row.ObservationId, row.PublicOverflow,
            Candidates: JsonSerializer.Deserialize<Candidate[]>(row.Candidates)!));
        var people = new PersonNameRepository(connection, transaction, token, timeout: 2);
        var comparisons = reviews.SelectMany(row => row.Value.Candidates.Select(c => (Owner: row.Key, Target: c.RepresentativeId))).ToArray();
        var groups = await people.ForPeopleAsync(ids.Concat(comparisons.Select(pair => pair.Target)).Distinct().ToArray());
        var excluded = await people.ExcludedAsync(comparisons, groups);
        var result = new Dictionary<Guid, ReviewedName>();
        foreach (var id in ids)
        {
            if (!groups.TryGetValue(id, out var owner) || id != owner.Root.Id)
                continue;
            var page = new NameMatchPage([], false);
            if (reviews.TryGetValue(id, out var review) && review.ObservationId == owner.Root.ObservationId)
            {
                var items = review.Candidates.Where(c => !excluded.Contains((id, c.RepresentativeId)))
                    .Select(c => Match(owner, groups.GetValueOrDefault(c.RepresentativeId), c))
                    .OfType<NameMatch>()
                    .OrderByDescending(item => item.MatchKind == "normalized")
                    .ThenBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Id)
                    .ToArray();
                // Never turn an incomplete overflow sample into a ranking.
                page = review.PublicOverflow || items.Length > 20
                    ? new NameMatchPage([], items.Length == 21)
                    : new NameMatchPage(items, false);
            }
            result[id] = new ReviewedName(owner.Root.Source, page);
        }
        return result;
    }

    private static NameMatch? Match(PersonNameGroup owner, PersonNameGroup? target, Candidate candidate)
    {
        if (target is null || target.Root.Id != candidate.RepresentativeId || !owner.CanCompare(target))
            return null;

        var left = owner.Root;
        if (candidate.OwnerWitness is { } witness)
        {
            if (witness.RepresentativeId != owner.Root.Id)
                return null;
            left = owner.Witness(witness.MemberId, witness.ObservationId);
        }

        var right = target.Witness(candidate.MemberId, candidate.MemberObservationId);
        if (left is null || right is null || PersonNameComparison.Compare(left.Name, right.Name) != candidate.MatchKind)
            return null;

        // A public profile is the destination. The source link always points
        // to the precise spelling, even if a different member supplied it.
        var targetReference = Reference(right);
        var ownerReference = Reference(left);
        if (targetReference is null && right != target.Root || ownerReference is null && left != owner.Root)
            return null;
        return new NameMatch(target.Root.Id, target.Root.DisplayName, target.Root.Source, candidate.MatchKind, targetReference,
            right == target.Root ? null : new NameWitness(right.DisplayName, right.Source, targetReference!),
            left == owner.Root ? null : new NameWitness(left.DisplayName, left.Source, ownerReference!));
    }

    private static string? Reference(PersonNameGroup.Member proof) =>
        CanonicalReads.Reference("person", proof.Source, proof.Revision, proof.ObservationKey);

    private sealed record NameReview(Guid Id, long ObservationId, bool PublicOverflow, string Candidates);
    private sealed record NameMatch(Guid Id, string Name, string Source, string MatchKind, string? SourceReference,
        NameWitness? TargetWitness, NameWitness? OwnerWitness);
    private sealed record NameWitness(string Name, string Source, string SourceReference);
    private sealed record NameMatchPage(NameMatch[] Items, bool Overflow);
    private sealed record ReviewedName(string Source, NameMatchPage NameMatches);
}
