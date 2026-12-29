namespace Demotrack.Core.Build;

// Une source peut ne parler que de personnes déjà suivies, comme la liste des administrateurs d'une société.
// Elle complète leur fiche. Quelqu'un que rien d'autre ne cite n'en a pas.
internal static class Followed
{
    // following : les sources qui ne créent pas de fiche. Le tri vient après le rapprochement : un homonyme ne suffit pas.
    internal static (Inputs Inputs, Matching Matching) Only(Inputs inputs, Matching matching, IReadOnlySet<string> following)
    {
        var added = inputs.People.Where(p => following.Contains(p.Source)).Select(p => p.Id).ToHashSet();
        int[] kept = [.. Enumerable.Range(0, matching.Cards.Length).Where(i => !matching.Cards[i].All(m => added.Contains(m.Mention)))];
        if (kept.Length == matching.Cards.Length)
            return (inputs, matching);

        var places = kept.Select((old, now) => (old, now)).ToDictionary(x => x.old, x => x.now);
        var left = matching.Cards.Where((_, i) => !places.ContainsKey(i)).SelectMany(card => card.Select(m => m.Mention)).ToHashSet();
        var facts = inputs.Facts.ToLookup(f => Left(f.PersonId) || Left(f.OtherPersonId));
        // L'organisme que seules ces personnes citaient part avec elles.
        var alone = facts[true].SelectMany(Bodies).Except(facts[false].SelectMany(Bodies)).ToHashSet();
        return (inputs with
        {
            People = [.. inputs.People.Where(p => !left.Contains(p.Id))],
            Organizations = [.. inputs.Organizations.Where(o => !(following.Contains(o.Source) && alone.Contains(o.Id)))],
            Facts = [.. facts[false]]
        }, matching with
        {
            Cards = [.. kept.Select(i => matching.Cards[i])],
            Homonyms = [.. matching.Homonyms.Where(h => places.ContainsKey(h.First) && places.ContainsKey(h.Second))
                .Select(h => h with { First = places[h.First], Second = places[h.Second] })]
        });

        bool Left(Guid? person) => person is { } id && left.Contains(id);

        static IEnumerable<Guid> Bodies(Fact fact) => new[] { fact.OrgId, fact.OtherOrgId }.OfType<Guid>();
    }
}
