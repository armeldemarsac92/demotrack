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
        var sites = cards.SelectMany((card, i) => card.Members.SelectMany(m => m.Mention.Identifiers).Where(n => n.Authority == "siret").Distinct().Select(n => (n.Value, i))).ToLookup(s => s.Value, s => s.i);
        var located = sites.SelectMany(s => s).ToHashSet();
        var units = cards.Select((card, i) => (card.Siren, i)).Where(c => c.Siren is not null).ToLookup(c => c.Siren!, c => c.i);
        var numbered = cards.SelectMany((card, i) => card.Members.SelectMany(m => m.Mention.Identifiers).Distinct().Select(n => (Number: n, i))).ToLookup(n => n.Number, n => n.i);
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

// Réunit les mentions d'organismes : même identifiant, puis même nom. Fonction pure.
internal static class Organizations
{
    // Les répertoires où deux numéros désignent toujours deux organismes. Ailleurs, un même ministère change de numéro à chaque législature.
    private static readonly string[] Registries = ["dila", "siren", "rna", "insee:COMM", "insee:DEP", "insee:REG"];

    private const string Recycled = "dila";

    // Le numéro d'inscription au registre de transparence de l'Union européenne. Il réunit les pièces d'un inscrit, sans dire quelle personne morale c'est :
    // son nom est cherché dans les répertoires, comme s'il n'avait pas de numéro.
    internal const string Registration = "ue:registre";
    internal const string Unidentified = $"(identifiers = '[]' OR identifiers->0->>'authority' = '{Registration}')";
    private static bool Official(Organization mention) => mention.Identifiers is [{ Authority: not Registration }, ..];

    // Une réponse de répertoire : le nom qui a été demandé, et si d'autres réponses n'ont pas été vues.
    internal const string Asked = "nom_demande";
    internal const string Partial = "liste_partielle";
    internal const string Closed = "fermé_le";
    // Le département du siège que l'organisme déclare lui-même, au jour de la pièce.
    internal const string Seat = "siège";
    // Un organisme que la pièce n'écrit pas : « Préfecture du Lot » pour un préfet du Lot. La valeur dit d'où il est déduit.
    internal const string Guessed = "déduit_de";

    internal static OrganizationCard[] Build(IReadOnlyList<Organization> mentions, Overrides overrides)
    {
        // Une réponse n'est pas une fiche : elle n'entre que dans celle du nom qu'elle identifie.
        mentions = [.. mentions.OrderBy(m => m.Attributes.ContainsKey(Asked)).ThenBy(m => m.Id)];
        var cited = mentions.TakeWhile(m => !m.Attributes.ContainsKey(Asked)).Count();
        // Un répertoire de communes est complet : il passe avant les réponses par SIREN.
        var answers = Enumerable.Range(cited, mentions.Count - cited).GroupBy(i => mentions[i].Attributes[Asked])
            .SelectMany(g => g.Any(i => mentions[i].Identifiers[0].Authority == "insee:COMM") ? g.Where(i => mentions[i].Identifiers[0].Authority == "insee:COMM") : g)
            .ToLookup(i => mentions[i].Attributes[Asked]);
        var numbers = Enumerable.Range(0, mentions.Count).Where(i => mentions[i].Identifiers.Length > 0).ToLookup(i => mentions[i].Identifiers[0]);
        var ambiguous = new Dictionary<int, Organization[]>();
        var index = mentions.Select((m, i) => (m.Id, i)).ToDictionary(m => m.Id, m => m.i);
        var of = mentions.Select((_, i) => new List<int> { i }).ToArray();
        var reasons = new string?[mentions.Count];
        var established = new bool[mentions.Count];
        var separated = Known(overrides.Separated).SelectMany(p => new[] { p, (First: p.Second, Second: p.First) }).ToLookup(p => p.First, p => p.Second);

        foreach (var (first, second) in Known(overrides.Joined))
            Join([first, second], "décision manuelle", true);
        var names = mentions.Take(cited).Select(m => OrgNames.Read(m.Label) is var name && m.Attributes.TryGetValue(Seat, out var seat) ? name with { Place = name.Place ?? seat.ToLowerInvariant() } : name).ToArray();
        var common = OrgNames.CommonWords(mentions.Zip(names, (m, name) => (Mention: m, Name: name)).Where(m => m.Mention.Attributes.ContainsKey("ministère")).Select(m => (m.Name, m.Mention.Label)));
        for (var i = 0; i < cited; i++)
            names[i] = names[i] with { Common = names[i].Form is null && !Official(mentions[i]) && common.Contains(names[i].Key) };
        // La première autorité est la plus précise : deux services au même SIREN restent deux fiches. Elle a pu renuméroter le même organisme.
        foreach (var same in Enumerable.Range(0, cited).SelectMany(i => mentions[i].Identifiers.TakeWhile(n => n.Authority == mentions[i].Identifiers[0].Authority).Select(n => (Number: n, i))).GroupBy(n => n.Number, n => n.i))
        {
            // L'annuaire réemploie la page d'un service disparu pour un autre : le numéro ne réunit que des noms proches.
            var left = same.Key.Authority == Recycled ? same.ToList() : [];
            if (left.Count == 0)
                Join([.. same], Reason(same.Key), true);
            while (left.Count > 0)
            {
                var alike = new List<int> { left[0] };
                for (var k = 0; k < alike.Count; k++)
                    alike.AddRange(left.Where(i => !alike.Contains(i) && OrgNames.Alike(names[alike[k]], names[i])).ToArray());
                left.RemoveAll(alike.Contains);
                Join([.. alike], Reason(same.Key), true);
            }
        }

        // Le sigle d'un service renommé vaut pour son dernier nom.
        var acronyms = OrgNames.Acronyms(names.Where((_, i) => mentions[i].Identifiers is not [{ Authority: Recycled }, ..] || of[i].All(j => mentions[j].LastSeen <= mentions[i].LastSeen)));
        // Un nom que plusieurs communes portent : le département ou la région du déclarant désigne la sienne.
        for (var i = 0; i < cited; i++)
            if (names[i].Place is null && Territory(mentions[i]) is { Count: > 0 } territory && answers[names[i].Key].ToArray() is { Length: > 1 } homonyms && Distinct(Preferred(homonyms)) > 1
                && homonyms.Where(a => territory.Any(t => mentions[a].Attributes.GetValueOrDefault(t.Key) == t.Value)).ToArray() is var near && Distinct(near) == 1)
                names[i] = names[i] with { Place = near.Select(a => mentions[a].Attributes.GetValueOrDefault("departement")).First(d => d is not null) };
        foreach (var same in Enumerable.Range(0, cited).GroupBy(i => (Key: acronyms.GetValueOrDefault(names[i].Key, names[i].Key), names[i].Place, names[i].Common)).Where(g => g.Key.Key.Length > 0)
            .SelectMany(g => g.Where(i => names[i].Form is not null).GroupBy(i => names[i].Form).Count() > 1 ? g.GroupBy(i => names[i].Form).Select(f => f.ToArray()) : [[.. g]]))
        {
            var reason = same.Select(i => Names.Label(mentions[i].Label)).Distinct().Count() == 1 ? "même libellé" : "même nom, écrit autrement";
            var labels = same.ToLookup(i => mentions[i].Identifiers.FirstOrDefault()?.Authority);
            var groups = labels.Where(g => !Registries.Contains(g.Key)).SelectMany(g => ByMinistry([.. g]))
                .Concat(labels.Where(g => Registries.Contains(g.Key)).SelectMany(g => g.GroupBy(i => of[i]).Select(v => v.ToArray()))).ToArray();
            foreach (var group in groups)
                Join(group, reason, false);
            // Un service disparu avant toutes les pièces qui citent ce nom n'est pas celui qu'elles citent, si un homonyme lui a survécu.
            var cites = same.Where(i => mentions[i].Identifiers is not [{ Authority: Recycled }, ..]).Select(i => mentions[i].FirstSeen).DefaultIfEmpty().Min();
            var survivors = groups.Where(g => mentions[g[0]].Identifiers is [{ Authority: Recycled }, ..] && of[g[0]].Max(i => mentions[i].LastSeen) >= cites).ToArray();
            if (survivors.Length > 0)
                groups = [.. groups.Where(g => mentions[g[0]].Identifiers is not [{ Authority: Recycled }, ..] || survivors.Contains(g))];
            // Plusieurs organismes portent ce libellé : rien ne dit lequel est cité.
            var identified = groups.Where(g => Official(mentions[g[0]])).ToArray();
            var registered = identified.Where(g => Registries.Contains(mentions[g[0]].Identifiers[0].Authority)).ToArray();
            if (identified.Length > 0 && (registered.Length < 2 || SameLegalUnit(registered))
                && identified.GroupBy(g => mentions[g[0]].Kind).All(kind => kind.Count() == 1))
                Join([.. groups.OrderByDescending(g => Official(mentions[g[0]])).SelectMany(g => g)], reason, false);
            // Un numéro absent du répertoire des communes n'en est pas un : « 75000 » n'est pas Paris.
            if (!same.Any(i => names[i].Common) && identified.All(g => mentions[g[0]].Identifiers[0] is { Authority: "insee:COMM" } number && numbers[number].All(i => i < cited)))
                Identify([.. same]);
        }
        // Le même numéro sous le même nom. Un numéro qui a changé de nom ne prouve rien.
        for (var i = 0; i < cited; i++)
            if (mentions[i].Identifiers is [var first, ..])
                Join([i, .. numbers[first].Where(a => a >= cited && mentions[a].Attributes[Asked] == names[i].Key && !Contradicted(a))], Reason(first), true);
        foreach (var same in Enumerable.Range(0, mentions.Count).Where(i => (i < cited || of[i].Count > 1) && mentions[i].Identifiers is [{ Authority: not Recycled }, ..]).GroupBy(i => mentions[i].Identifiers[0]))
            Join([.. same], Reason(same.Key), true);
        return [.. of.Distinct().Where(members => members.Any(i => i < cited)).Select(Card)];

        // Un service de l'annuaire et une personne morale du même nom, que leurs SIREN ne contredisent pas.
        bool SameLegalUnit(int[][] pair) => pair.Length == 2 && pair.Count(g => mentions[g[0]].Identifiers[0].Authority == "siren") == 1
            && pair.SelectMany(g => g).SelectMany(i => mentions[i].Identifiers).Where(n => n.Authority == "siren").Distinct().Count() == 1;

        // « Cabinet du ministre » : un nom qu'aucun répertoire ne connaît, dans les actes de plusieurs ministères, désigne plusieurs organismes.
        IEnumerable<int[]> ByMinistry(int[] same) => mentions[same[0]].Identifiers.Length == 0 && !answers[names[same[0]].Key].Concat(answers[names[same[0]].Asked]).Any()
            && same.GroupBy(i => mentions[i].Attributes.GetValueOrDefault("ministère")).Where(m => m.Key is not null).Skip(1).Any()
                ? same.GroupBy(i => mentions[i].Attributes.GetValueOrDefault("ministère")).Select(m => m.ToArray()) : [same];

        static string Reason(MentionIdentifier number) => $"même identifiant officiel ({number.Authority} {number.Value})";

        // SIRENE connaît tous les employeurs. Le répertoire des associations complète, quand SIRENE ne connaît pas ce nom.
        int[] Preferred(int[] found) => found.Any(i => mentions[i].Identifiers[0].Authority != "rna") ? [.. found.Where(i => mentions[i].Identifiers[0].Authority != "rna")] : found;

        int Distinct(int[] found) => found.Select(i => mentions[i].Identifiers[0]).Distinct().Count();

        // Deux répertoires donnent deux noms à ce numéro de commune.
        bool Contradicted(int answer) => mentions[answer].Identifiers[0] is { Authority: "insee:COMM" } number
            && numbers[number].Any(i => i >= cited && mentions[i].Attributes[Asked] != mentions[answer].Attributes[Asked]);

        static IReadOnlyDictionary<string, string> Territory(Organization mention) =>
            mention.Attributes.Where(a => a.Key is "departement" or "region").ToDictionary();

        // Un seul organisme du répertoire porte ce nom, avec une nature juridique compatible.
        void Identify(int[] same)
        {
            var name = names[same[0]] with { Key = acronyms.GetValueOrDefault(names[same[0]].Key, names[same[0]].Key) };
            var form = same.Select(i => names[i].Form).FirstOrDefault(f => f is not null);
            // La réponse à la question précise l'emporte sur celles du même nom dans tout le pays.
            var precise = answers[name.Asked];
            var found = Preferred([.. (precise.Any() || name.Place is null ? precise : answers[name.Key].Where(i => string.Equals(mentions[i].Attributes.GetValueOrDefault("departement"), name.Place, StringComparison.OrdinalIgnoreCase)))
                .Where(i => OrgNames.Fits(form, mentions[i].Attributes.GetValueOrDefault("nature_juridique")))])
                // Un organisme fermé avant le début de la fonction n'est pas celui où elle est exercée.
                .Where(i => !(mentions[i].Attributes.GetValueOrDefault(Closed) is { } closed && DateOnly.Parse(closed, CultureInfo.InvariantCulture) < same.Max(s => mentions[s].Held ?? (mentions[s].Attributes.ContainsKey(Seat) ? mentions[s].FirstSeen : null)))).ToArray();
            if (Distinct(found) == 1 && !found.Any(i => mentions[i].Attributes.ContainsKey(Partial) || Contradicted(i)))
                Join([.. found, .. same], name.Place is null ? "seul organisme de ce nom dans le répertoire" : "seul organisme de ce nom dans ce département", false);
            else if (found.Length > 0)
                ambiguous[same[0]] = [.. found.Select(i => mentions[i])];
        }

        IEnumerable<(int First, int Second)> Known(IEnumerable<(Guid First, Guid Second)> pairs) =>
            pairs.Where(p => index.ContainsKey(p.First) && index.ContainsKey(p.Second)).Select(p => (index[p.First], index[p.Second]));

        void Join(int[] members, string reason, bool certain)
        {
            foreach (var i in members.Skip(1))
            {
                var (kept, added) = (of[members[0]], of[i]);
                if (kept != added)
                {
                    if (added.Any(a => separated[a].Any(b => of[b] == kept)))
                        continue;
                    kept.AddRange(added);
                    foreach (var a in added)
                        of[a] = kept;
                }
                foreach (var linked in new[] { members[0], i })
                    (reasons[linked], established[linked]) = (certain && !established[linked] ? reason : reasons[linked] ?? reason, established[linked] || certain);
            }
        }

        OrganizationCard Card(List<int> members)
        {
            // Le nom affiché vient d'un répertoire si possible, dans sa dernière édition, sinon du nom daté le plus récent, sinon de l'écriture la plus fréquente.
            var writings = members.GroupBy(i => mentions[i].Label).ToDictionary(g => g.Key, g => g.Count());
            var shown = members.Where(i => i < cited).Select(i => mentions[i]).OrderByDescending(m => Registries.Contains(m.Identifiers.FirstOrDefault()?.Authority) ? m.LastSeen : default)
                .ThenByDescending(m => m.Identifiers.Length > 0).ThenByDescending(m => m.Attributes.GetValueOrDefault("depuis"), StringComparer.Ordinal).ThenByDescending(m => writings[m.Label]).ThenBy(m => m.Label, StringComparer.Ordinal).First();
            var sirens = members.SelectMany(i => mentions[i].Identifiers).Where(i => i.Authority == "siren").Select(i => i.Value).Distinct().Take(2).ToArray();
            // Le numéro du registre européen ne dit pas quelle personne morale c'est : seul le nom rattache l'inscrit à un organisme identifié.
            bool Named(int i) => mentions[i].Identifiers is [{ Authority: Registration }, ..] && members.Any(m => Official(mentions[m]));
            return new(shown.Label, shown.Kind, sirens is [var siren] ? siren : null, members.Any(i => Official(mentions[i])),
                [.. members.Order().Select(i => new OrganizationMember(mentions[i], !mentions[i].Attributes.ContainsKey(Guessed) && !Named(i) && (members.Count == 1 || established[i] || mentions[i].Identifiers.Length > 0),
                    [.. new[] { Named(i) ? "rattaché par le nom, sans numéro officiel commun" : reasons[i], mentions[i].Attributes.TryGetValue(Guessed, out var origin) ? $"déduit de la {origin}" : null }.OfType<string>()]))]) { Common = members.All(i => i < cited && names[i].Common), Ambiguous = members.Any(ambiguous.ContainsKey), Candidates = [.. members.SelectMany(i => ambiguous.GetValueOrDefault(i, []))] };
        }
    }
}
