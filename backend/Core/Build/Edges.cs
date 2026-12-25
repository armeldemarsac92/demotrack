namespace Demotrack.Core.Build;

// Un lien entre deux fiches : il tient à un épisode, ou à un fait entre organismes.
internal sealed record Edge(Guid Id, string Kind, bool FromPerson, Guid From, bool ToPerson, Guid To, string? Label, DateOnly? Start, DateOnly? End, Guid? Episode, Fact? Fact);

internal static class Edges
{
    // org : la fiche de chaque mention d'organisme.
    internal static Edge[] Build(IEnumerable<Episode> episodes, IEnumerable<Fact> facts, Func<Guid, Guid> org)
    {
        var held = episodes.ToArray();
        return
        [
            .. held.Where(e => e.Org is not null).Select(e => Of(e, e.Kind, false, e.Org!.Value)),
            .. held.Where(e => e.Other is { } other && other != e.Person).Select(e => Of(e, "travaille pour", true, e.Other!.Value)),
            // Du service vers celui dont il dépend. Le même lien lu plusieurs fois garde sa pièce la plus récente.
            .. facts.Where(f => f is { PersonId: null, OrgId: not null, OtherOrgId: not null }).Select(f => (Fact: f, From: org(f.OrgId!.Value), To: org(f.OtherOrgId!.Value)))
                .Where(f => f.From != f.To).GroupBy(f => (f.Fact.Kind, f.From, f.To)).Select(same => same.OrderByDescending(f => f.Fact.LastSeen).ThenBy(f => f.Fact.Id).First())
                .Select(f => new Edge(Ids.From("lien", f.Fact.Kind, f.From.ToString(), f.To.ToString()), f.Fact.Kind, false, f.From, false, f.To, null,
                    f.Fact.StartsOn, f.Fact.EndsOn, null, f.Fact))
        ];
    }

    private static Edge Of(Episode episode, string kind, bool toPerson, Guid to) =>
        new(Ids.From("lien", episode.Id.ToString(), to.ToString()), kind, true, episode.Person, toPerson, to, episode.Title, episode.Start?.On, episode.End?.On, episode.Id, null);
}
