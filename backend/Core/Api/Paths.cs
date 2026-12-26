using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

internal sealed record NodeShown(string Kind, Guid Id, string Name);
// Un lien entre deux organismes. Proof : l'affirmation qui l'atteste. Upward : From dépend de To. Pour une succession, From est le nouvel organisme.
internal sealed record TieShown(string Kind, bool Upward, DateOnly? On, DateOnly? SeenOn, Guid Proof);
// Total : les fonctions qui relient ces deux fiches. Episodes : les plus récentes.
internal sealed record StepShown(NodeShown From, NodeShown To, int Total, EpisodeShown[] Episodes, TieShown[] Ties);
// Steps est vide quand aucun chemin n'est trouvé.
internal sealed record PathShown(NodeShown From, NodeShown To, StepShown[] Steps);

// Le plus court chemin entre deux fiches : un parcours en largeur depuis chacune, qui s'arrête à la première rencontre.
internal static class Paths
{
    private const int Longest = 4;
    // Une fiche reliée à plus de fiches que cela ne rapproche personne : l'Assemblée, un ministère, une grande commission. Elle reste un départ ou une arrivée possible.
    private const int MostNeighbours = 200;
    private const int MostEpisodes = 3;
    // Un homonyme n'est pas un lien. Un classement range des services dans une catégorie. Détenir des parts d'une même banque ne rapproche pas deux personnes.
    private static readonly string General = $"kind NOT IN ('homonyme possible', 'classement', 'participation financière', '{SireneHistorique.Renaming}') AND activity_id IS NULL";

    private sealed class Side(Guid start)
    {
        internal Dictionary<Guid, Guid> Parents { get; } = new() { [start] = start };
        internal Guid[] Frontier { get; set; } = [start];

        internal IEnumerable<Guid> Back(Guid node)
        {
            for (; ; node = Parents[node])
            {
                yield return node;
                if (Parents[node] == node)
                    yield break;
            }
        }
    }

    internal static async Task<PathShown?> ReadAsync(NpgsqlConnection db, Guid askedFrom, Guid askedTo, CancellationToken token)
    {
        if (await NodeAsync(db, askedFrom, token) is not { } from || await NodeAsync(db, askedTo, token) is not { } to)
            return null;
        var nodes = from.Id == to.Id ? [] : await FindAsync(db, from.Id, to.Id, token);
        var shown = (await db.QueryAsync<NodeShown>(new CommandDefinition($"""
            SELECT 'personne' AS kind, id, name FROM {Database.Live}.person WHERE id = ANY (@nodes) UNION ALL SELECT 'organisme', id, name FROM {Database.Live}.org WHERE id = ANY (@nodes)
            """, new { nodes }, cancellationToken: token))).ToDictionary(n => n.Id);
        var steps = new List<StepShown>();
        foreach (var (a, b) in nodes.Zip(nodes.Skip(1)))
        {
            var ties = (await db.QueryAsync<(string Kind, bool Upward, DateOnly? On, DateOnly? SeenOn, Guid? Proof, Guid? Episode)>(new CommandDefinition($"""
                SELECT kind, from_id = @a, starts_on, last_seen, claim_id, episode_id FROM {Database.Live}.edge WHERE (from_id = @a AND to_id = @b OR from_id = @b AND to_id = @a) AND {General} ORDER BY last_seen DESC NULLS LAST, kind, id
                """, new { a, b }, cancellationToken: token))).ToArray();
            var episodes = ties.Select(t => t.Episode).OfType<Guid>().Distinct().ToArray();
            steps.Add(new(shown[a], shown[b], episodes.Length,
                await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@episodes) ORDER BY coalesce(e.starts_on, e.last_seen) DESC, e.title, e.id LIMIT @most", new { episodes, most = MostEpisodes }, token),
                [.. ties.Where(t => t.Proof is not null).DistinctBy(t => (t.Kind, t.Upward)).Select(t => new TieShown(t.Kind, t.Upward, t.On, t.SeenOn, t.Proof!.Value))]));
        }
        return new(from, to, [.. steps]);
    }

    private static async Task<NodeShown?> NodeAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        foreach (var (kind, table) in new[] { ("personne", "person"), ("organisme", "org") })
            if (await Reads.CurrentAsync(db, table, asked, token) is { } id)
                return new(kind, id, await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.{table} WHERE id = @id", new { id }, cancellationToken: token)));
        return null;
    }

    // Les fiches du chemin, du départ à l'arrivée. Entre deux chemins de même longueur, celui qui passe par la fiche la moins reliée : le lien est plus précis.
    private static async Task<Guid[]> FindAsync(NpgsqlConnection db, Guid from, Guid to, CancellationToken token)
    {
        Side left = new(from), right = new(to);
        for (var length = 0; length < Longest && left.Frontier.Length > 0 && right.Frontier.Length > 0; length++)
        {
            var (side, other) = left.Frontier.Length <= right.Frontier.Length ? (left, right) : (right, left);
            var near = await NeighboursAsync(db, side.Frontier, token);
            var reached = new List<Guid>();
            foreach (var node in side.Frontier.Where(n => n == from || n == to || near[n].Count() <= MostNeighbours).OrderBy(n => near[n].Count()).ThenBy(n => n))
                foreach (var next in near[node])
                    if (side.Parents.TryAdd(next, node))
                        reached.Add(next);
            side.Frontier = [.. reached];
            var met = reached.Where(other.Parents.ContainsKey).ToArray();
            var around = met.Length == 0 ? null : await NeighboursAsync(db, met, token);
            if (met.Where(n => n == from || n == to || around![n].Count() <= MostNeighbours).OrderBy(n => around![n].Count()).ThenBy(n => n).Cast<Guid?>().FirstOrDefault() is { } middle)
                return [.. left.Back(middle).Reverse(), .. right.Back(middle).Skip(1)];
        }
        return [];
    }

    private static async Task<ILookup<Guid, Guid>> NeighboursAsync(NpgsqlConnection db, Guid[] nodes, CancellationToken token) =>
        (await db.QueryAsync<(Guid Near, Guid Far)>(new CommandDefinition($"""
            SELECT from_id, to_id FROM {Database.Live}.edge WHERE from_id = ANY (@nodes) AND {General} UNION SELECT to_id, from_id FROM {Database.Live}.edge WHERE to_id = ANY (@nodes) AND {General}
            """, new { nodes }, cancellationToken: token))).ToLookup(n => n.Near, n => n.Far);
}
