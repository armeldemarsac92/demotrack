using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed record PositionEpisode(long Id, long[] Observations);
internal sealed record EpisodeSelection(HashSet<long> Additional, HashSet<long> Hidden,
    Dictionary<long, PositionEpisode> Episodes);

internal sealed record EpisodePair(long Primary, long Support, bool SameEpisode);
internal sealed record MandatePair(long Claim, long Decision);

// A plan is bound to the caller's repeatable-read transaction. Candidate ids
// allow ordering. Only public, unambiguous adjudications make a fact.
internal sealed class PositionEpisodes
{
    private readonly PositionEpisodeRepository repository;
    private readonly List<MandatePair> mandates;
    private readonly List<EpisodePair> reviewed;
    private readonly bool person;
    private readonly bool collapse;
    private readonly Dictionary<long, int> local;
    private readonly HashSet<long> proposed;

    private PositionEpisodes(PositionEpisodeRepository repository, List<MandatePair> mandates,
        List<EpisodePair> reviewed, long[] positions, bool person, bool collapse, bool includeMandates)
    {
        this.repository = repository;
        this.mandates = mandates;
        this.reviewed = reviewed;
        this.person = person;
        this.collapse = collapse;
        HasMandates = mandates.Count != 0;
        local = positions.Select((id, rank) => (id, rank)).ToDictionary(p => p.id, p => p.rank);
        proposed = collapse && includeMandates ? mandates.SelectMany(m => new[] { m.Claim, m.Decision }).ToHashSet() : [];
    }

    public bool HasMandates { get; }
    public long[] Proposals => proposed.ToArray();

    public static async Task<PositionEpisodes> ForMembersAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] members, bool person, CancellationToken token, bool collapse = true,
        bool includeMandates = true)
    {
        var repository = new PositionEpisodeRepository(connection, transaction);
        var positions = await repository.MemberPositionsAsync(members, person, token);
        return await PrepareAsync(repository, positions, person, collapse, includeMandates, token);
    }

    public static async Task<Dictionary<long, PositionEpisode>> ForObservationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] observationIds, CancellationToken token, GraphIdentityReads? identities = null)
    {
        var repository = new PositionEpisodeRepository(connection, transaction, identities);
        var plan = await PrepareAsync(repository, observationIds.Distinct().ToArray(), false, false, false, token);
        var selection = await plan.ForPageAsync(observationIds, token);
        return observationIds.Distinct().Where(selection.Episodes.ContainsKey)
            .ToDictionary(id => id, id => selection.Episodes[id]);
    }

    private static async Task<PositionEpisodes> PrepareAsync(PositionEpisodeRepository repository,
        long[] positions, bool person, bool collapse, bool includeMandates, CancellationToken token)
    {
        if (positions.Length == 0)
            return new(repository, [], [], positions, person, collapse, includeMandates);

        var mandates = await repository.MandatesAsync(positions, token);
        var pairs = await repository.OfficialEpisodesAsync(positions, token);
        var candidates = await repository.DeclarationsAsync(positions, token);
        var activities = DeclaredCareerEpisodes.Candidates(candidates);
        if (pairs.Count > 0 || activities.Length > 0)
        {
            var ids = pairs.SelectMany(pair => new[] { pair.Primary, pair.Support })
                .Concat(activities.Select(role => role.ObservationId)).Distinct().ToArray();
            var visible = await repository.VisibleAsync(ids, token);
            pairs.RemoveAll(pair => !visible.Contains(pair.Primary) || !visible.Contains(pair.Support));
            var roles = activities.Where(r => visible.Contains(r.ObservationId)).ToArray();
            if (roles.Length > 1)
            {
                var participants = await repository.ParticipantsAsync(roles, token);
                pairs.AddRange(DeclaredCareerEpisodes.Match(roles, participants));
            }
        }
        return new(repository, mandates, pairs, positions, person, collapse, includeMandates);
    }

    public async Task<EpisodeSelection> ForPageAsync(long[] chunk, CancellationToken token)
    {
        if (mandates.Count != 0 && TakeMandates(chunk) is { Count: > 0 } selected)
        {
            var proofs = await repository.MandateProofsAsync(selected, token);
            var ids = proofs.SelectMany(pair => new[] { pair.Primary, pair.Support }).Distinct().ToArray();
            var visible = await repository.VisibleAsync(ids, token);
            reviewed.AddRange(proofs.Where(pair => visible.Contains(pair.Primary) && visible.Contains(pair.Support)));
        }
        return Select(reviewed);
    }

    private EpisodeSelection Select(List<EpisodePair> pairs)
    {
        var current = pairs.Distinct().GroupBy(pair => (Math.Min(pair.Primary, pair.Support), Math.Max(pair.Primary, pair.Support)))
            .SelectMany(group => group.Count() == 1 ? group.AsEnumerable() : group.Where(pair => !pair.SameEpisode))
            .ToArray();
        // If two adjudications propose different representatives for a witness,
        // keep both episodes until their competition is resolved.
        var ambiguous = current.Where(pair => pair.SameEpisode).GroupBy(pair => pair.Support)
            .Where(group => group.Select(pair => pair.Primary).Distinct().Count() > 1).Select(group => group.Key).ToHashSet();
        var matches = current.Where(pair => pair.SameEpisode && !ambiguous.Contains(pair.Support)).ToArray();
        var representatives = matches.Select(pair => pair.Primary).ToHashSet();
        matches = matches.Where(pair => !representatives.Contains(pair.Support)).ToArray();
        var additional = matches.Select(pair => pair.Primary).Where(proposed.Contains).ToHashSet();
        if (person)
            additional.UnionWith(current.Where(pair => !pair.SameEpisode)
                .SelectMany(pair => new[] { pair.Primary, pair.Support }).Where(proposed.Contains));

        HashSet<long> hidden = [];
        Dictionary<long, PositionEpisode> episodes = [];
        foreach (var group in matches.GroupBy(match => match.Primary))
        {
            var episode = new PositionEpisode(group.Key, group.Select(pair => pair.Support).Prepend(group.Key).Distinct().Order().ToArray());
            foreach (var id in episode.Observations)
                episodes.Add(id, episode);

            // A common fact does not change the source or organization of the requested row.
            // A legal unit can cover several local statements of this same fact.
            if (collapse)
            {
                var candidates = episode.Observations.Where(local.ContainsKey).ToArray();
                var representative = local.ContainsKey(group.Key) || additional.Contains(group.Key)
                    ? group.Key : candidates.OrderBy(id => local[id]).FirstOrDefault();
                hidden.UnionWith(candidates.Where(id => id != representative));
            }
        }
        return new(additional, hidden, episodes);
    }

    private List<MandatePair> TakeMandates(long[] chunk)
    {
        var relevant = chunk.ToHashSet();
        // Include competitors even when their position would be on another page.
        int previous;
        do
        {
            previous = relevant.Count;
            foreach (var pair in mandates)
                if (relevant.Contains(pair.Claim) || relevant.Contains(pair.Decision))
                {
                    relevant.Add(pair.Claim);
                    relevant.Add(pair.Decision);
                }
            foreach (var pair in reviewed)
                if (relevant.Contains(pair.Primary) || relevant.Contains(pair.Support))
                {
                    relevant.Add(pair.Primary);
                    relevant.Add(pair.Support);
                }
        } while (previous != relevant.Count);
        // The cursor and its proof reads share a repeatable-read transaction.
        var selected = mandates.Where(m => relevant.Contains(m.Claim)).ToList();
        mandates.RemoveAll(m => relevant.Contains(m.Claim));
        return selected;
    }
}
