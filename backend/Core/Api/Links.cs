using Dapper;
using Demotrack.Core.Build;
using Npgsql;

namespace Demotrack.Core.Api;

// Les liens d'un même type entre deux fiches. Total : le nombre de fonctions ou d'activités. Un rattachement compte pour un, même lu dans plusieurs pièces. First et Last : leurs années. Proof : la pièce la plus récente. Doubts : ce qui rend le lien probable.
internal sealed record LinkShownBy(string Kind, int Total, int? First, int? Last, string Level, Guid Proof, Doubt[] Doubts);
internal sealed record LinkedShown(NodeShown Card, LinkShownBy Link);
// Total : le nombre de fiches reliées par ce type. Items : les plus reliées, ou une page.
internal sealed record LinkGroupShown(string Kind, int Total, LinkedShown[] Items);
internal sealed record LinksShown(NodeShown Card, LinkGroupShown[] Groups, KindShown[] Kinds);
// Une fiche reliée aux deux. From et To : ses liens avec chacune.
internal sealed record CommonCard(NodeShown Card, LinkShownBy[] From, LinkShownBy[] To);
internal sealed record CommonShown(NodeShown From, NodeShown To, StepShown Direct, int Total, CommonCard[] Items, KindShown[] Kinds);

// Tout ce qui est relié à une fiche, et ce que deux fiches ont en commun.
internal static class Links
{
    internal const int PageSize = 50;
    private const int MostPerKind = 10;

    // Crowded : l'autre fiche a trop de liens de ce type, comme une assemblée avec ses membres.
    private sealed record Row(Guid Id, string Kind, Guid Other, Array Years, Array? Counts, Guid? Episode, Guid? Proof, string? Level, bool Crowded);
    private sealed record Group(string Kind, Guid Other, Row[] Rows, int Total, int? First, int? Last);

    // Un seul type demandé : une page de ses fiches. Sinon, les premières de chaque type.
    internal static async Task<LinksShown?> ReadAsync(NpgsqlConnection db, Guid asked, Limits limits, int page, CancellationToken token)
    {
        if (await Paths.NodeAsync(db, asked, token) is not { } card || card.Kind == Paths.Activity)
            return null;
        var (kinds, wanted) = await Paths.WantedAsync(db, limits, token);
        var single = limits.Kinds is { Length: 1 };
        var groups = (await LinkedAsync(db, card.Id, wanted, token)).GroupBy(g => g.Kind).OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (Kind: k.Key, Total: k.Count(),
            Items: k.OrderByDescending(g => g.Total).ThenByDescending(g => g.Last).ThenBy(g => g.Other).Skip(single ? (page - 1) * PageSize : 0).Take(single ? PageSize : MostPerKind).ToArray())).ToArray();
        var shown = await ShownAsync(db, [card.Id], [.. groups.SelectMany(g => g.Items)], wanted, token);
        var names = (await Paths.CardsAsync(db, [.. groups.SelectMany(g => g.Items).Select(i => i.Other).Distinct()], token)).ToDictionary(n => n.Id);
        return new(card, [.. groups.Select(g => new LinkGroupShown(g.Kind, g.Total, [.. g.Items.Where(shown.ContainsKey).Select(i => new LinkedShown(names[i.Other], shown[i]))]))], kinds);
    }

    internal static async Task<CommonShown?> CommonAsync(NpgsqlConnection db, Guid askedFrom, Guid askedTo, Limits limits, int page, CancellationToken token)
    {
        if (await Paths.NodeAsync(db, askedFrom, token) is not { } from || await Paths.NodeAsync(db, askedTo, token) is not { } to || from.Id == to.Id || from.Kind == Paths.Activity || to.Kind == Paths.Activity)
            return null;
        var (kinds, wanted) = await Paths.WantedAsync(db, limits, token);
        var left = (await LinkedAsync(db, from.Id, wanted, token)).ToLookup(g => g.Other);
        var right = (await LinkedAsync(db, to.Id, wanted, token)).ToLookup(g => g.Other);
        // D'abord les fiches qui rapprochent vraiment : une assemblée ou un ministère vient en dernier.
        var both = left.Where(g => right.Contains(g.Key)).Select(g => (Other: g.Key, Crowded: Crowd(g) || Crowd(right[g.Key]), Total: Math.Min(g.Sum(x => x.Total), right[g.Key].Sum(x => x.Total))))
            .OrderBy(c => c.Crowded).ThenByDescending(c => c.Total).ThenBy(c => c.Other).ToArray();
        var items = both.Skip((page - 1) * PageSize).Take(PageSize).Select(c => c.Other).ToArray();
        var shown = await ShownAsync(db, [from.Id, to.Id], [.. items.SelectMany(i => left[i].Concat(right[i]))], wanted, token);
        var names = (await Paths.CardsAsync(db, items, token)).ToDictionary(n => n.Id);
        return new(from, to, await Paths.StepAsync(db, from, to, wanted, token), both.Length, [.. items.Select(i => new CommonCard(names[i], Of(left[i]), Of(right[i])))], kinds);

        static bool Crowd(IEnumerable<Group> groups) => groups.All(g => g.Rows.All(r => r.Crowded));
        LinkShownBy[] Of(IEnumerable<Group> groups) => [.. groups.Where(shown.ContainsKey).Select(g => shown[g]).OrderBy(l => l.Kind, StringComparer.Ordinal)];
    }

    private static async Task<Group[]> LinkedAsync(NpgsqlConnection db, Guid id, Paths.Wanted wanted, CancellationToken token)
    {
        var rows = await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT id, kind, CASE WHEN from_id = @id THEN to_id ELSE from_id END AS other, years, counts, episode_id AS episode, coalesce(claim_id, activity_id) AS proof, level, CASE WHEN from_id = @id THEN to_crowded ELSE from_crowded END AS crowded
            FROM {Database.Live}.edge WHERE (from_id = @id OR to_id = @id) AND from_id <> to_id AND {Paths.Chosen}
            """, new { id, wanted.Kinds, wanted.Years }, cancellationToken: token));
        return [.. rows.GroupBy(r => (r.Kind, r.Other)).Select(g =>
        {
            var years = g.SelectMany(r => (int[])r.Years).Where(y => y > 0 && wanted.Fits(y)).Select(y => (int?)y).ToArray();
            return new Group(g.Key.Kind, g.Key.Other, [.. g], g.Sum(r => r.Counts is null ? r.Episode is null ? 0 : 1 : ((int[])r.Years).Zip((int[])r.Counts).Where(y => wanted.Fits(y.First)).Sum(y => y.Second)) + (g.Any(r => r is { Counts: null, Episode: null }) ? 1 : 0), years.Min(), years.Max());
        })];
    }

    // Ajoute à chaque lien montré sa pièce la plus récente, dans la période demandée.
    private static async Task<Dictionary<Group, LinkShownBy>> ShownAsync(NpgsqlConnection db, Guid[] ends, Group[] groups, Paths.Wanted wanted, CancellationToken token)
    {
        var latest = groups.ToDictionary(g => g, g => g.Rows.OrderByDescending(r => ((int[])r.Years).Where(y => wanted.Fits(y)).DefaultIfEmpty().Max()).ThenBy(r => r.Id).First());
        var episodes = (await Reads.EpisodesAsync(db, "WHERE e.id = ANY (@ids)", new { ids = latest.Values.Select(r => r.Episode).OfType<Guid>().Distinct().ToArray() }, token)).ToDictionary(e => e.Id);
        var activities = wanted.Years is null ? [] : (await db.QueryAsync<(Guid Edge, Guid Activity)>(new CommandDefinition($"""
            SELECT DISTINCT ON (e.id) e.id, a.id FROM {Database.Live}.edge e JOIN core.activity a ON a.id = ANY (e.recent) WHERE e.id = ANY (@ids) AND extract(year FROM a.starts_on)::int = ANY (@years) ORDER BY e.id, a.starts_on DESC, a.record_key DESC, a.id
            """, new { ids = latest.Values.Where(r => r.Counts is not null).Select(r => r.Id).ToArray(), wanted.Years }, cancellationToken: token))).ToDictionary(a => a.Edge, a => a.Activity);
        var links = latest.Select(l => (l.Key, Link: Of(l.Key, l.Value))).Where(l => l.Link is not null).ToDictionary(l => l.Key, l => l.Link!);
        // Un lien entre organismes n'a pas de niveau à lui : il vaut ce que vaut sa pièce.
        bool Stated(Group group) => latest[group] is { Episode: null, Level: null };
        var doubts = await Doubts.ReadAsync(db, links.Where(l => l.Value.Level == "probable" || Stated(l.Key)).Select(l => l.Value).Select(l => l.Proof), links.Keys.Select(g => g.Other).Concat(ends), token);
        return links.ToDictionary(l => l.Key, l =>
        {
            Doubt[] why = [.. doubts[l.Value.Proof].Where(d => d.Id == l.Key.Other || ends.Contains(d.Id)).Concat(Served(l.Key)).DistinctBy(d => d.Id)];
            return l.Value with { Level = why.Length > 0 && Stated(l.Key) ? "probable" : l.Value.Level, Doubts = why };
        });

        // Un ministre reconnu par sa seule signature.
        IEnumerable<Doubt> Served(Group group) => group.Kind == Edges.WorksFor && latest[group].Episode is { } id && episodes.GetValueOrDefault(id) is { EmployerReasons: { } reasons, Employer: { } employer } ? [new(employer.Id, employer.Name, reasons)] : [];

        LinkShownBy? Of(Group group, Row row)
        {
            var episode = row.Episode is { } id ? episodes.GetValueOrDefault(id) : null;
            Guid? proof = episode?.Proofs.MaxBy(p => (wanted.Fits(p.EditionOn?.Year), p.EditionOn))?.Id ?? (row.Counts is not null && wanted.Years is not null ? activities.TryGetValue(row.Id, out var activity) ? activity : null : row.Proof);
            // Une fonction est probable par la personne ou par l'organisme.
            return proof is { } known ? new(group.Kind, group.Total, group.First, group.Last, episode is { Level: "probable" } or { OrganizationReasons: not null } || Served(group).Any() ? "probable" : row.Level ?? "établi", known, []) : null;
        }
    }
}
