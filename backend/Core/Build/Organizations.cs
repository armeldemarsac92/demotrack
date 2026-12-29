using System.Globalization;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Une mention d'organisme dans sa fiche. Seul un identifiant officiel ou une décision manuelle l'établit.
internal sealed record OrganizationMember(Organization Mention, bool Established, string[] Reasons);

// Une fiche d'organisme. Identified est faux pour un simple libellé, qu'aucune source n'identifie.
internal sealed record OrganizationCard(string Name, string? Kind, string? Siren, bool Identified, OrganizationMember[] Members)
{
    // Plusieurs organismes d'un répertoire portent ce nom.
    internal bool Ambiguous { get; init; }
    internal Organization[] Candidates { get; init; } = [];
    // Un nom commun : « cabinet », « territoires ».
    internal bool Common { get; init; }

    // Les noms qu'aucune autre source n'identifie : combien le répertoire en rattache.
    internal static Lookup Count(IEnumerable<OrganizationCard> cards)
    {
        var (linked, ambiguous, unknown) = (0L, 0L, 0L);
        foreach (var card in cards)
        {
            var asked = card.Members.Where(m => m.Mention.Identifiers.Length == 0).Select(m => m.Mention.Label).Distinct().Count();
            if (card.Members.Any(m => m.Mention.Attributes.ContainsKey(Organizations.Asked)))
                linked += asked;
            else if (card.Ambiguous)
                ambiguous += asked;
            else if (!card.Identified)
                unknown += asked;
        }
        return new(linked, ambiguous, unknown);
    }

    // Les mentions sans nom, qui ne donnent qu'un numéro. L'établissement d'un SIRET va à la fiche qui porte ce SIRET.
    // Sinon à la seule fiche de la personne morale, sauf si elle désigne un autre établissement.
    internal static IEnumerable<(Organization Mention, int Card, string Reason)> Follow(IReadOnlyList<OrganizationCard> cards, IEnumerable<Organization> nameless)
    {
        var numbers = cards.SelectMany((card, i) => card.Members.SelectMany(m => m.Mention.Identifiers).Distinct().Select(n => (Number: n, i))).ToArray();
        var numbered = numbers.ToLookup(n => n.Number, n => n.i);
        var sites = numbers.Where(n => n.Number.Authority == "siret").ToLookup(n => n.Number.Value, n => n.i);
        var located = sites.SelectMany(s => s).ToHashSet();
        var units = cards.Select((card, i) => (card.Siren, i)).Where(c => c.Siren is not null).ToLookup(c => c.Siren!, c => c.i);
        foreach (var mention in nameless)
            foreach (var number in mention.Identifiers)
            {
                var found = number.Authority switch { "siret" => sites[number.Value], "siren" => units[number.Value], _ => numbered[number] };
                if (found.Take(2).ToArray() is [var card] && (number.Authority == "siret" || !located.Contains(card)))
                {
                    yield return (mention, card, $"même identifiant officiel ({number.Authority} {number.Value})");
                    break;
                }
            }
    }
}

internal sealed record Lookup(long Linked, long Ambiguous, long Unknown);

// Ce que les attributs et les numéros d'une mention d'organisme veulent dire, et l'entrée du rapprochement.
internal static class Organizations
{
    // Les répertoires où deux numéros désignent toujours deux organismes. Ailleurs, un même ministère change de numéro à chaque législature.
    private static readonly string[] Registries = ["dila", "siren", "rna", "insee:COMM", "insee:DEP", "insee:REG"];

    // L'annuaire réemploie ses numéros.
    private const string Recycled = "dila";

    // Le numéro d'inscription au registre de transparence de l'Union européenne. Il réunit les pièces d'un inscrit, sans dire quelle personne morale c'est :
    // son nom est cherché dans les répertoires, comme s'il n'avait pas de numéro.
    internal const string Registration = "ue:registre";
    internal const string Unidentified = $"(identifiers = '[]' OR identifiers->0->>'authority' = '{Registration}')";

    // Une réponse de répertoire : le nom qui a été demandé, et si d'autres réponses n'ont pas été vues.
    internal const string Asked = "nom_demande";
    internal const string Partial = "liste_partielle";
    internal const string Closed = "fermé_le";
    // Le département du siège que l'organisme déclare lui-même, au jour de la pièce.
    internal const string Seat = "siège";
    // Un organisme que la pièce n'écrit pas : « Préfecture du Lot » pour un préfet du Lot. La valeur dit d'où il est déduit.
    internal const string Guessed = "déduit_de";

    internal static bool IsOfficial(Organization mention) => mention.Identifiers is [{ Authority: not Registration }, ..];
    internal static bool IsRegistered(Organization mention) => mention.Identifiers is [{ Authority: Registration }, ..];
    internal static bool IsListed(string? authority) => Registries.Contains(authority);
    internal static bool IsRecycled(Organization mention) => mention.Identifiers is [{ Authority: Recycled }, ..];
    internal static bool IsRecycled(MentionIdentifier number) => number.Authority == Recycled;

    internal static OrganizationCard[] Build(IReadOnlyList<Organization> mentions, Overrides overrides) => new OrganizationMatcher(mentions, overrides).Run();
}
