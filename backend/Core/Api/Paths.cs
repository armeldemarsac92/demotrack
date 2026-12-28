using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

internal sealed record NodeShown(string Kind, Guid Id, string Name);
// Un lien entre deux organismes. Proof : l'affirmation qui l'atteste. Upward : From dépend de To. Pour une succession, From est le nouvel organisme.
internal sealed record TieShown(string Kind, bool Upward, DateOnly? On, DateOnly? SeenOn, Guid Proof, Doubt[] Doubts);
// Une activité partagée, avec les rôles de chacun. Du côté d'une activité choisie comme départ ou arrivée, les rôles sont vides.
internal sealed record TakenShown(Guid Id, string Title, DateShown? Date, string[] FromRoles, string[] ToRoles);
// Les activités d'un même type que partagent deux fiches. Total : leur nombre. First et Last : leurs années. Activities : les plus récentes. Doubts : ce qui rend le lien probable.
internal sealed record SharedShown(string Kind, int Total, int? First, int? Last, string Level, TakenShown[] Activities, Doubt[] Doubts);
// Total : les fonctions qui relient ces deux fiches. Episodes : les plus récentes.
internal sealed record StepShown(NodeShown From, NodeShown To, int Total, EpisodeShown[] Episodes, TieShown[] Ties, SharedShown[] Shared);
// Un type de lien présent dans les données. Chosen : le chemin peut passer par lui.
internal sealed record KindShown(string Kind, bool Chosen);
// Steps est vide quand aucun chemin n'est trouvé.
internal sealed record PathShown(NodeShown From, NodeShown To, StepShown[] Steps, KindShown[] Kinds);
// Des années, bornes comprises, et des types de lien. Sans type, ceux qui servent d'ordinaire.
internal sealed record Limits(int? From = null, int? To = null, string[]? Kinds = null);

// Le plus court chemin entre deux fiches ou deux activités : un parcours en largeur depuis chacune, qui s'arrête à la première rencontre.
internal static class Paths
{
    private const int Longest = 4;
    internal const string Activity = "activité";
    private const int MostEpisodes = 3;
    private const int MostActivities = 3;
    // Un homonyme n'est pas un lien. Un ancien nom, une création ou une suppression ne concernent qu'une fiche.
    private const string Link = "kind <> 'homonyme possible' AND from_id <> to_id";
    // Écartés tant qu'on ne les demande pas. Un classement range des services dans une catégorie. Détenir des parts d'une même banque ne rapproche pas deux personnes.
    private static readonly string[] Loose = ["classement", "participation financière"];
    internal const string Chosen = "kind = ANY (@kinds) AND (@years::int[] IS NULL OR years && @years)";

    // Years : vide quand aucune période n'est demandée.
    internal sealed record Wanted(string[] Kinds, string[] Refused, int[]? Years)
    {
        internal bool Fits(int? year) => Years is null || year is { } known && Years.Contains(known);
    }
    private sealed record TieRow(string Kind, bool Upward, DateOnly? On, DateOnly? Until, DateOnly? SeenOn, Guid? Proof, Guid? Episode, Array? Recent, Array Years, Array? Counts, string? Level);
    private sealed record TakenRow(Guid Id, string Kind, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, Array FromRoles, Array ToRoles, bool Sure);

    private sealed class Side(Guid start, bool waiting)
    {
        // Une activité s'ouvre d'abord : ses participants sont le vrai départ.
        internal bool Waiting { get; set; } = waiting;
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

    internal static async Task<PathShown?> ReadAsync(NpgsqlConnection db, Guid askedFrom, Guid askedTo, Limits limits, CancellationToken token)
    {
        if (await NodeAsync(db, askedFrom, token) is not { } from || await NodeAsync(db, askedTo, token) is not { } to)
            return null;
        var (kinds, wanted) = await WantedAsync(db, limits, token);
        var nodes = from.Id == to.Id ? [] : await FindAsync(db, from, to, wanted, token);
        var shown = (await CardsAsync(db, nodes, token)).Concat([from, to]).DistinctBy(n => n.Id).ToDictionary(n => n.Id);
        var steps = new List<StepShown>();
        foreach (var (a, b) in nodes.Zip(nodes.Skip(1)))
            steps.Add(await StepAsync(db, shown[a], shown[b], wanted, token));
        return new(from, to, [.. steps], kinds);
    }

    internal static Task<IEnumerable<NodeShown>> CardsAsync(NpgsqlConnection db, Guid[] ids, CancellationToken token) => db.QueryAsync<NodeShown>(new CommandDefinition($"""
        SELECT 'personne' AS kind, id, name FROM {Database.Live}.person WHERE id = ANY (@ids) UNION ALL SELECT 'organisme', id, name FROM {Database.Live}.org WHERE id = ANY (@ids)
        """, new { ids }, cancellationToken: token));

    internal static async Task<(KindShown[], Wanted)> WantedAsync(NpgsqlConnection db, Limits limits, CancellationToken token)
    {
        var kinds = (await db.QueryAsync<string>(new CommandDefinition($"SELECT DISTINCT kind FROM {Database.Live}.edge WHERE {Link}", cancellationToken: token))).Order(StringComparer.Ordinal)
            .Select(kind => new KindShown(kind, limits.Kinds is { Length: > 0 } asked ? asked.Contains(kind) : !Loose.Contains(kind))).ToArray();
        return (kinds, new Wanted([.. kinds.Where(k => k.Chosen).Select(k => k.Kind)], [.. kinds.Where(k => !k.Chosen).Select(k => k.Kind)], Years(limits.From, limits.To)));
    }

    // Les années d'une période, bornes comprises. Vide sans période. Ce qui n'a pas d'année certaine disparaît dès qu'une période est choisie.
    internal static int[]? Years(int? from, int? to)
    {
        var (first, last) = (Math.Clamp(from ?? 1700, 1700, 2200), Math.Clamp(to ?? 2200, 1700, 2200));
        return from is null && to is null ? null : [.. Enumerable.Range(first, Math.Max(0, last - first + 1))];
    }

    // Tout ce qui relie directement deux fiches, dans les limites demandées.
    internal static async Task<StepShown> StepAsync(NpgsqlConnection db, NodeShown from, NodeShown to, Wanted wanted, CancellationToken token)
    {
        var ties = (await db.QueryAsync<TieRow>(new CommandDefinition($"""
            SELECT kind, from_id = @a AS upward, starts_on AS "on", ends_on AS until, last_seen AS seenOn, claim_id AS proof, episode_id AS episode, recent, years, counts, level FROM {Database.Live}.edge
            WHERE (from_id = @a AND to_id = @b OR from_id = @b AND to_id = @a) AND {Chosen} ORDER BY last_seen DESC NULLS LAST, kind, id
            """, new { a = from.Id, b = to.Id, wanted.Kinds, wanted.Years }, cancellationToken: token))).ToArray();
        var proven = ties.Where(t => t.Proof is not null).DistinctBy(t => (t.Kind, t.Upward)).ToArray();
        var doubts = await Doubts.ReadAsync(db, proven.Select(t => t.Proof!.Value), [from.Id, to.Id], token);
        var episodes = ties.Select(t => t.Episode).OfType<Guid>().Distinct().ToArray();
        return new(from, to, episodes.Length,
            await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@episodes) ORDER BY coalesce(e.starts_on, e.last_seen) DESC, e.title, e.id LIMIT @most", new { episodes, most = MostEpisodes }, token),
            [.. proven.Select(t => new TieShown(t.Kind, t.Upward, t.On, t.SeenOn, t.Proof!.Value, [.. doubts[t.Proof!.Value]]))],
            await SharedAsync(db, from.Id, to.Id, [.. ties.Where(t => t.Recent is not null)], wanted, token));
    }

    // Les activités que deux fiches partagent, ou la participation d'une fiche à l'activité choisie.
    private static async Task<SharedShown[]> SharedAsync(NpgsqlConnection db, Guid a, Guid b, TieRow[] ties, Wanted wanted, CancellationToken token)
    {
        const string cards = $"(SELECT mention_id, person_id AS id, level FROM {Database.Live}.person_member WHERE person_id = ANY (@pair) UNION ALL SELECT mention_id, org_id, level FROM {Database.Live}.org_member WHERE org_id = ANY (@pair))";
        var taken = (await db.QueryAsync<TakenRow>(new CommandDefinition($"""
            SELECT a.id, a.kind, concat_ws(' : ', p.title, a.title) AS title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision,
                coalesce(array_agg(DISTINCT t.role) FILTER (WHERE c.id = @a), ARRAY[]::text[]) AS fromRoles, coalesce(array_agg(DISTINCT t.role) FILTER (WHERE c.id = @b), ARRAY[]::text[]) AS toRoles, bool_or(c.level = 'établi') AS sure
            FROM (SELECT * FROM core.activity WHERE id = ANY (@ids) AND {Ballots.Published}) a LEFT JOIN core.activity p ON p.id = a.parent_id
                JOIN (SELECT * FROM core.participation WHERE activity_id = ANY (@ids) AND {Ballots.Published}) t ON t.activity_id = a.id JOIN {cards} c ON c.mention_id = coalesce(t.person_id, t.org_id)
            GROUP BY a.id, a.kind, a.title, a.starts_raw, a.starts_on, a.starts_precision, a.record_key, p.title HAVING count(DISTINCT c.id) = 2 OR a.id = ANY (@pair)
            ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC, a.id
            """, new { a, b, pair = new[] { a, b }, ids = ties.SelectMany(t => (Guid[])t.Recent!).Append(a).Append(b).ToArray() }, cancellationToken: token))).ToArray();
        var doubts = await Doubts.ReadAsync(db, taken.Select(t => t.Id), [a, b], token);
        return [.. taken.Where(t => t.Id == a || t.Id == b).Select(t => new SharedShown(t.Kind, 1, t.StartsOn?.Year, t.StartsOn?.Year, t.Sure ? "établi" : "probable", [Shown(t)], t.Sure ? [] : Why([t.Id]))),
            .. ties.Select(Within).Where(t => t.Activities.Length > 0)];

        SharedShown Within(TieRow tie)
        {
            var years = ((int[])tie.Years).Zip((int[])tie.Counts!).Where(y => wanted.Fits(y.First)).ToArray();
            var dated = years.Where(y => y.First > 0).Select(y => (int?)y.First).ToArray();
            var shown = taken.Where(t => ((Guid[])tie.Recent!).Contains(t.Id) && wanted.Fits(t.StartsOn?.Year)).Take(MostActivities).ToArray();
            return new(tie.Kind, years.Sum(y => y.Second), dated.Min(), dated.Max(), tie.Level!, [.. shown.Select(Shown)], tie.Level == "probable" ? Why(shown.Select(t => t.Id)) : []);
        }
        Doubt[] Why(IEnumerable<Guid> activities) => [.. activities.SelectMany(id => doubts[id]).DistinctBy(d => d.Id)];
        static TakenShown Shown(TakenRow t) => new(t.Id, t.Title, t.StartsOn is { } on ? new(t.StartsRaw, on, t.StartsPrecision!) : null, (string[])t.FromRoles, (string[])t.ToRoles);
    }

    internal static async Task<NodeShown?> NodeAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        foreach (var (kind, table) in new[] { ("personne", "person"), ("organisme", "org") })
            if (await Reads.CurrentAsync(db, table, asked, token) is { } id)
                return new(kind, id, await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.{table} WHERE id = @id", new { id }, cancellationToken: token)));
        return await db.QueryFirstOrDefaultAsync<NodeShown>(new CommandDefinition($"SELECT '{Activity}' AS kind, id, title AS name FROM core.activity WHERE id = @asked AND {Ballots.Published}", new { asked }, cancellationToken: token));
    }

    // Les fiches du chemin, du départ à l'arrivée. Entre deux chemins de même longueur, celui qui passe par la fiche la moins reliée : le lien est plus précis.
    private static async Task<Guid[]> FindAsync(NpgsqlConnection db, NodeShown from, NodeShown to, Wanted wanted, CancellationToken token)
    {
        Guid[] ends = [from.Id, to.Id];
        Side left = new(from.Id, from.Kind == Activity), right = new(to.Id, to.Kind == Activity);
        for (var length = 0; length < Longest && left.Frontier.Length > 0 && right.Frontier.Length > 0; length++)
        {
            var side = left.Waiting ? left : right.Waiting ? right : left.Frontier.Length <= right.Frontier.Length ? left : right;
            var other = side == left ? right : left;
            side.Waiting = false;
            var near = await NeighboursAsync(db, side.Frontier, ends, wanted, token);
            var reached = new List<Guid>();
            foreach (var node in side.Frontier.OrderBy(n => near[n].Count()).ThenBy(n => n))
                foreach (var next in near[node])
                    if (side.Parents.TryAdd(next, node))
                        reached.Add(next);
            side.Frontier = [.. reached];
            var met = reached.Where(other.Parents.ContainsKey).ToArray();
            if (met.Length == 0)
                continue;
            var around = await NeighboursAsync(db, met, ends, wanted, token);
            var middle = met.OrderBy(n => around[n].Count()).ThenBy(n => n).First();
            return [.. left.Back(middle).Reverse(), .. right.Back(middle).Skip(1)];
        }
        return [];
    }

    // Un lien ne sert que si aucune des deux fiches n'en a trop de ce type. Le départ et l'arrivée font exception.
    private static async Task<ILookup<Guid, Guid>> NeighboursAsync(NpgsqlConnection db, Guid[] nodes, Guid[] ends, Wanted wanted, CancellationToken token) =>
        (await db.QueryAsync<(Guid Near, Guid Far)>(new CommandDefinition($"""
            WITH open AS (SELECT from_id, to_id FROM {Database.Live}.edge WHERE (from_id = ANY (@nodes) OR to_id = ANY (@nodes)) AND {Chosen} AND (NOT from_crowded OR from_id = ANY (@ends)) AND (NOT to_crowded OR to_id = ANY (@ends))),
                taking AS (SELECT activity_id, person_id, org_id FROM core.participation WHERE activity_id IN (SELECT id FROM core.activity WHERE id = ANY (@chosen) AND kind <> ALL (@refused) AND (@years::int[] IS NULL OR extract(year FROM starts_on)::int = ANY (@years))) AND {Ballots.Published})
            SELECT from_id, to_id FROM open WHERE from_id = ANY (@nodes) UNION SELECT to_id, from_id FROM open WHERE to_id = ANY (@nodes)
            UNION SELECT t.activity_id, m.person_id FROM taking t JOIN {Database.Live}.person_member m ON m.mention_id = t.person_id
            UNION SELECT t.activity_id, m.org_id FROM taking t JOIN {Database.Live}.org_member m ON m.mention_id = t.org_id
            """, new { nodes, ends, chosen = nodes.Intersect(ends).ToArray(), wanted.Kinds, wanted.Refused, wanted.Years }, cancellationToken: token))).ToLookup(n => n.Near, n => n.Far);
}
