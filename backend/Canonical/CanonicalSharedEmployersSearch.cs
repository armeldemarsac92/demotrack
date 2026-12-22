using System.Data;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalSharedEmployers
{
    private sealed record EmploymentEpisode(long FactId, EmploymentRow Primary, EmploymentRow[] Observations);
    private sealed record Group(Guid Id, int People, EmploymentEpisode[] Roles);

    private static async Task<EmployerPage> ReadAsync(NpgsqlDataSource dataSource, Selection selection, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition(
            "SET TRANSACTION READ ONLY; SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan",
            transaction: transaction, cancellationToken: token));
        var repository = new EmploymentRepository(connection, transaction);
        var candidates = await repository.CandidatesAsync(selection, token);
        var pairs = SharedGroups(candidates).SelectMany(group => group).ToArray();
        var careers = new CareerSearchRepository(connection, transaction);
        var offices = await careers.PublicOfficesAsync(pairs.Select(role => role.WorkerId).Distinct().ToArray(), token);
        var proven = pairs.Where(role => offices.ContainsKey(role.WorkerId))
            .Select(role => role with
            {
                ResponsibilityId = offices[role.WorkerId].Id,
                ResponsibilityHolder = offices[role.WorkerId].PersonId
            });
        var eligible = SharedGroups(proven);
        var ordered = selection.Legacy
            ? eligible.OrderBy(group => group.First().EmployerName, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.Key)
            : eligible.OrderBy(group => group.Key);
        var groups = ordered.Skip(selection.Skip).Take(selection.Size + 1).ToArray();
        if (groups.Length == 0)
            return new([], null);

        var page = groups.Take(selection.Size).ToArray();
        var ids = page.SelectMany(group => group).Select(role => role.EvidenceId).Distinct().ToArray();
        var episodes = await PositionEpisodes.ForObservationsAsync(connection, transaction, ids, token);
        var secondary = await PositionPublication.VisibleSupportsAsync(connection, transaction,
            ids.Select(id => (id, id)).ToArray(), token);
        var ranked = page.Select(group => Rank(group, episodes, secondary)).ToArray();
        var slices = ranked.Select(group => group.Roles.Skip(selection.PositionAfter).Take(selection.PositionLimit).ToArray()).ToArray();
        var displayed = slices.SelectMany(slice => slice).SelectMany(role => role.Observations).ToArray();
        if (displayed.Length == 0)
            return new([], null);

        var proofs = await repository.ProofsAsync(displayed.SelectMany(role => role.EvidenceIds).Distinct().ToArray(), token);
        var bridges = await CanonicalIdentityReads.MemberProofsAsync(connection, transaction,
            displayed.SelectMany(role => role.Links()), token);
        var items = ranked.Select((group, index) =>
        {
            var head = group.Roles[0].Primary;
            var positions = slices[index].Select(episode => Describe(episode, proofs, bridges)).ToArray();
            var consumed = selection.PositionAfter + positions.Length;
            return new EmployerGroup(group.Id, new Entity(group.Id, head.EmployerName, head.EmployerKind, head.Siren),
                group.People, positions, group.Roles.Length > consumed ? consumed : null);
        }).ToArray();
        await transaction.CommitAsync(token);
        return new(items, groups.Length > selection.Size ? items[^1].Id : null);
    }

    // Recheck the search condition after disqualifying anyone without a public office.
    private static IEnumerable<IGrouping<Guid, EmploymentRow>> SharedGroups(IEnumerable<EmploymentRow> rows) =>
        rows.GroupBy(role => (role.GroupId, role.WorkerId))
            .Where(person => person.Any(role => !role.TemporalConflict && role.TemporalStatus != "planned"))
            .SelectMany(person => person)
            .GroupBy(role => role.GroupId).Where(group =>
                group.Any(role => role.WorkerMatches || role.EmployerMatches) &&
                group.Any(role => role.WorkerId != group.First().WorkerId));

    // Work on confirmed episodes within the same pair only. A second declaration
    // remains a proof and does not displace another worker from the first page.
    private static Group Rank(IGrouping<Guid, EmploymentRow> employer, Dictionary<long, PositionEpisode> episodes,
        ILookup<long, long> secondary)
    {
        var people = employer.Select(role => role with { SecondaryIds = secondary[role.EvidenceId].ToArray() })
            .GroupBy(role => role.WorkerId).ToArray();
        var ranked = people.SelectMany(person => EpisodesOf(person, episodes)
            .Select((role, occurrence) => (role, occurrence)))
            .OrderBy(item => item.occurrence)
            .ThenByDescending(item => item.role.Observations.Any(row => row.WorkerMatches))
            .ThenByDescending(item => item.role.Primary.EffectiveFrom, StringComparer.Ordinal)
            .ThenBy(item => item.role.Primary.Source, StringComparer.Ordinal)
            .ThenBy(item => item.role.Primary.ObservationKey, StringComparer.Ordinal)
            .Select(item => item.role).ToArray();
        return new(employer.Key, people.Length, ranked);
    }

    private static IOrderedEnumerable<EmploymentEpisode> EpisodesOf(IEnumerable<EmploymentRow> roles,
        Dictionary<long, PositionEpisode> episodes) =>
        roles.GroupBy(role => episodes.GetValueOrDefault(role.EvidenceId)?.Id ?? role.EvidenceId)
            .Select(group =>
            {
                var observations = group.OrderByDescending(row => row.EvidenceId == group.Key)
                    .ThenBy(row => row.Source, StringComparer.Ordinal).ThenBy(row => row.ObservationKey, StringComparer.Ordinal).ToArray();
                return new EmploymentEpisode(group.Key, observations[0], observations);
            })
            .OrderByDescending(role => role.Primary.EffectiveFrom, StringComparer.Ordinal)
            .ThenBy(role => role.Primary.Source, StringComparer.Ordinal)
            .ThenBy(role => role.Primary.ObservationKey, StringComparer.Ordinal);

    private static Employment Describe(EmploymentEpisode episode, ILookup<long, Proof> proofs,
        ILookup<(Guid, Guid), CanonicalIdentityReads.MemberProof> bridges)
    {
        var row = episode.Primary;
        var pieces = episode.Observations.SelectMany(role => role.Describe(proofs)).ToArray();
        var primary = pieces.Single(proof => proof.EvidenceId == row.EvidenceId && proof.ReferenceKind is not null);
        var links = episode.Observations.SelectMany(role => role.Links()).Distinct();
        var supports = pieces.Concat(links.SelectMany(link => bridges[link]).Select(Proof.From))
            .Where(proof => proof != primary)
            .DistinctBy(proof => (proof.SourceReference, proof.Source, proof.DocumentSha256, proof.Locator))
            .OrderBy(proof => proof.EvidenceRole, StringComparer.Ordinal)
            .ThenBy(proof => proof.Source, StringComparer.Ordinal)
            .ThenBy(proof => proof.ObservationKey, StringComparer.Ordinal)
            .ThenBy(proof => proof.DocumentKey, StringComparer.Ordinal).ToArray();
        return new(new Position(row, primary, episode.FactId), new Entity(row.WorkerId, row.WorkerName, "person"),
            supports, row.RelationType);
    }
}
