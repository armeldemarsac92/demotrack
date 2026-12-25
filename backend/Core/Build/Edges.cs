using Demotrack.Core.Sources;

namespace Demotrack.Core.Build;

// Un lien entre deux fiches : il tient à un épisode, ou à un fait entre organismes.
internal sealed record Edge(Guid Id, string Kind, bool FromPerson, Guid From, bool ToPerson, Guid To, string? Label, DateOnly? Start, DateOnly? End, Guid? Episode, Fact? Fact);

internal static class Edges
{
    // org : la fiche de chaque mention d'organisme. siren : la fiche de ce numéro, si une seule le porte.
    internal static Edge[] Build(IEnumerable<(Fact Fact, Guid Card)> renamings, IEnumerable<Episode> episodes, IEnumerable<Fact> facts, Func<Guid, Guid> org, Func<string, Guid?> siren)
    {
        var held = episodes.ToArray();
        // Une société est reprise quand elle cesse et que son siège passe à une autre, à un mois près. Vendre un établissement ne suffit pas.
        var closed = facts.Where(f => f.Kind == SireneHistorique.Closing).ToLookup(f => f.Attributes["siret"], f => f.StartsOn);
        return
        [
            .. held.Where(e => e.Org is not null).Select(e => Of(e, e.Kind, false, e.Org!.Value)),
            .. held.Where(e => e.Other is { } other && other != e.Person).Select(e => Of(e, "travaille pour", true, e.Other!.Value)),
            // Un ancien nom relie une fiche à elle-même : il se publie, se prouve et se retire comme les autres liens.
            .. renamings.Select(r => new Edge(Ids.From("lien", r.Fact.Id.ToString(), r.Card.ToString()), r.Fact.Kind, false, r.Card, false, r.Card, r.Fact.Title, r.Fact.StartsOn, r.Fact.EndsOn, null, r.Fact)),
            // Du service vers celui dont il dépend. Le même lien lu plusieurs fois garde sa pièce la plus récente, mais chaque décret d'attributions reste.
            .. facts.Where(f => f.PersonId is null && (f.Attributes.GetValueOrDefault("siret") is not { } seat || closed[seat].Any(on => Math.Abs(on!.Value.DayNumber - f.StartsOn?.DayNumber ?? int.MaxValue) <= 31))).Select(f => (Fact: f, From: Card(f.OrgId, f, "siren"), To: Card(f.OtherOrgId, f, "siren_remplacé")))
                .Where(f => f is { From: not null, To: not null }).Select(f => (f.Fact, From: f.From!.Value, To: f.To!.Value))
                .Where(f => f.From != f.To).GroupBy(f => (f.Fact.Kind, f.From, f.To, Act: f.Fact.Attributes.GetValueOrDefault("texte"))).Select(same => same.OrderByDescending(f => f.Fact.LastSeen).ThenBy(f => f.Fact.Id).First())
                .Select(f => new Edge(Ids.From(["lien", f.Fact.Kind, f.From.ToString(), f.To.ToString(), .. f.Fact.Attributes.GetValueOrDefault("texte") is { } act ? new[] { act } : []]), f.Fact.Kind, false, f.From, false, f.To, null,
                    f.Fact.StartsOn, f.Fact.EndsOn, null, f.Fact))
        ];

        Guid? Card(Guid? mention, Fact fact, string number) => mention is { } known ? org(known) : fact.Attributes.GetValueOrDefault(number) is { } value ? siren(value) : null;
    }

    private static Edge Of(Episode episode, string kind, bool toPerson, Guid to) =>
        new(Ids.From("lien", episode.Id.ToString(), to.ToString()), kind, true, episode.Person, toPerson, to, episode.Title, episode.Start?.On, episode.End?.On, episode.Id, null);
}
