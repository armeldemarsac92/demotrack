using System.Globalization;
using static Demotrack.Core.Build.Organizations;

namespace Demotrack.Core.Build;

// Réunit les mentions d'organismes : même identifiant, puis même nom. Mêmes entrées, mêmes fiches.
internal sealed class OrganizationMatcher
{
    private const string Municipality = "insee:COMM", Department = "departement", Ministry = "ministère";

    private readonly IReadOnlyList<Organization> mentions;
    // Les premières mentions viennent des pièces. Les suivantes sont les réponses des répertoires.
    private readonly int cited;
    private readonly ILookup<string, int> answers;
    private readonly ILookup<MentionIdentifier, int> numbers;
    private readonly OrganizationGroups groups;
    private readonly OrgName[] names;
    private readonly Dictionary<int, Organization[]> ambiguous = [];
    private IReadOnlyDictionary<string, string> acronyms = new Dictionary<string, string>();

    internal OrganizationMatcher(IReadOnlyList<Organization> received, Overrides overrides)
    {
        // Une réponse n'est pas une fiche : elle n'entre que dans celle du nom qu'elle identifie.
        mentions = [.. received.OrderBy(m => m.Attributes.ContainsKey(Asked)).ThenBy(m => m.Id)];
        cited = mentions.TakeWhile(m => !m.Attributes.ContainsKey(Asked)).Count();
        // Un répertoire de communes est complet : il passe avant les réponses par SIREN.
        answers = Enumerable.Range(cited, mentions.Count - cited).GroupBy(i => mentions[i].Attributes[Asked])
            .SelectMany(g => g.Any(IsMunicipality) ? g.Where(IsMunicipality) : g).ToLookup(i => mentions[i].Attributes[Asked]);
        numbers = Enumerable.Range(0, mentions.Count).Where(i => mentions[i].Identifiers.Length > 0).ToLookup(i => mentions[i].Identifiers[0]);
        groups = new(mentions, overrides);
        names = ReadNames();
    }

    internal OrganizationCard[] Run()
    {
        JoinSameNumbers();
        // Le sigle d'un service renommé vaut pour son dernier nom.
        acronyms = OrgNames.Acronyms(names.Where((_, i) => !IsRecycled(mentions[i]) || groups.Of(i).All(j => mentions[j].LastSeen <= mentions[i].LastSeen)));
        PlaceHomonyms();
        foreach (var same in SameNames())
            JoinSameName(same);
        JoinAnswers();
        return [.. groups.All.Where(members => members.Any(i => i < cited)).Select(Card)];
    }

    private bool IsMunicipality(int mention) => mentions[mention].Identifiers[0].Authority == Municipality;

    private OrgName[] ReadNames()
    {
        var read = mentions.Take(cited).Select(m => OrgNames.Read(m.Label) is var name && m.Attributes.TryGetValue(Seat, out var seat)
            ? name with { Place = name.Place ?? seat.ToLowerInvariant() } : name).ToArray();
        var common = OrgNames.CommonWords(mentions.Zip(read, (m, name) => (Mention: m, Name: name)).Where(m => m.Mention.Attributes.ContainsKey(Ministry))
            .Select(m => (m.Name, m.Mention.Label)));
        // Le lieu entre parenthèses fait partie du nom quand un organisme officiel le porte ainsi.
        var official = read.Where((name, i) => name.Place is null && IsOfficial(mentions[i])).Select(name => name.Key).ToHashSet();
        read = [.. read.Select((name, i) => name.Located is { } located && !mentions[i].Attributes.ContainsKey(Seat) && official.Contains(located)
            ? name with { Key = located, Place = null } : name)];
        return [.. read.Select((name, i) => name with { Common = name.Form is null && !IsOfficial(mentions[i]) && common.Contains(name.Key) })];
    }

    // La première autorité est la plus précise : deux services au même SIREN restent deux fiches. Elle a pu renuméroter le même organisme.
    private void JoinSameNumbers()
    {
        foreach (var same in Enumerable.Range(0, cited)
            .SelectMany(i => mentions[i].Identifiers.TakeWhile(n => n.Authority == mentions[i].Identifiers[0].Authority).Select(n => (Number: n, i)))
            .GroupBy(n => n.Number, n => n.i))
        {
            // L'annuaire réemploie la page d'un service disparu pour un autre : le numéro ne réunit que des noms proches.
            var left = IsRecycled(same.Key) ? same.ToList() : [];
            if (left.Count == 0)
                groups.Join([.. same], Reason(same.Key), true);
            while (left.Count > 0)
            {
                var alike = new List<int> { left[0] };
                for (var k = 0; k < alike.Count; k++)
                    alike.AddRange(left.Where(i => !alike.Contains(i) && OrgNames.Alike(names[alike[k]], names[i])).ToArray());
                left.RemoveAll(alike.Contains);
                groups.Join([.. alike], Reason(same.Key), true);
            }
        }
    }

    // Un nom que plusieurs communes portent : le département ou la région du déclarant désigne la sienne.
    private void PlaceHomonyms()
    {
        for (var i = 0; i < cited; i++)
        {
            if (names[i].Place is not null || Territory(mentions[i]) is not { Count: > 0 } territory
                || answers[names[i].Key].ToArray() is not { Length: > 1 } homonyms || Distinct(Preferred(homonyms)) < 2)
                continue;
            var near = homonyms.Where(a => territory.Any(t => mentions[a].Attributes.GetValueOrDefault(t.Key) == t.Value)).ToArray();
            if (Distinct(near) == 1)
                names[i] = names[i] with { Place = near.Select(a => mentions[a].Attributes.GetValueOrDefault(Department)).First(d => d is not null) };
        }
    }

    // Les mentions de même nom au même endroit. Deux formes juridiques différentes les séparent.
    private IEnumerable<int[]> SameNames() => Enumerable.Range(0, cited)
        .GroupBy(i => (Key: acronyms.GetValueOrDefault(names[i].Key, names[i].Key), names[i].Place, names[i].Common)).Where(g => g.Key.Key.Length > 0)
        .SelectMany(g => g.Where(i => names[i].Form is not null).GroupBy(i => names[i].Form).Count() > 1
            ? g.GroupBy(i => names[i].Form).Select(f => f.ToArray()) : [[.. g]]);

    private void JoinSameName(int[] same)
    {
        var reason = same.Select(i => Names.Label(mentions[i].Label)).Distinct().Count() == 1 ? "même libellé" : "même nom, écrit autrement";
        var labels = same.ToLookup(i => mentions[i].Identifiers.FirstOrDefault()?.Authority);
        var found = labels.Where(g => !IsListed(g.Key)).SelectMany(g => ByMinistry([.. g]))
            .Concat(labels.Where(g => IsListed(g.Key)).SelectMany(g => g.GroupBy(groups.Of).Select(v => v.ToArray()))).ToArray();
        foreach (var group in found)
            groups.Join(group, reason, false);
        found = Surviving(same, found);

        // Plusieurs organismes portent ce libellé : rien ne dit lequel est cité.
        var identified = found.Where(g => IsOfficial(mentions[g[0]])).ToArray();
        var registered = identified.Where(g => IsListed(mentions[g[0]].Identifiers[0].Authority)).ToArray();
        if (identified.Length > 0 && (registered.Length < 2 || SameLegalUnit(registered)) && identified.GroupBy(g => mentions[g[0]].Kind).All(kind => kind.Count() == 1))
            groups.Join([.. found.OrderByDescending(g => IsOfficial(mentions[g[0]])).SelectMany(g => g)], reason, false);
        // Un numéro absent du répertoire des communes n'en est pas un : « 75000 » n'est pas Paris.
        if (!same.Any(i => names[i].Common) && identified.All(g => IsMunicipality(g[0]) && numbers[mentions[g[0]].Identifiers[0]].All(i => i < cited)))
            Identify(same);
    }

    // Un service disparu avant toutes les pièces qui citent ce nom n'est pas celui qu'elles citent, si un homonyme lui a survécu.
    private int[][] Surviving(int[] same, int[][] found)
    {
        var cites = same.Where(i => !IsRecycled(mentions[i])).Select(i => mentions[i].FirstSeen).DefaultIfEmpty().Min();
        var survivors = found.Where(g => IsRecycled(mentions[g[0]]) && groups.Of(g[0]).Max(i => mentions[i].LastSeen) >= cites).ToArray();
        return survivors.Length == 0 ? found : [.. found.Where(g => !IsRecycled(mentions[g[0]]) || survivors.Contains(g))];
    }

    // Le même numéro sous le même nom. Un numéro qui a changé de nom ne prouve rien.
    private void JoinAnswers()
    {
        for (var i = 0; i < cited; i++)
            if (mentions[i].Identifiers is [var first, ..])
                groups.Join([i, .. numbers[first].Where(a => a >= cited && mentions[a].Attributes[Asked] == names[i].Key && !Contradicted(a))], Reason(first), true);
        foreach (var same in Enumerable.Range(0, mentions.Count)
            .Where(i => (i < cited || groups.Of(i).Count > 1) && mentions[i].Identifiers.Length > 0 && !IsRecycled(mentions[i])).GroupBy(i => mentions[i].Identifiers[0]))
            groups.Join([.. same], Reason(same.Key), true);
    }

    // Un service de l'annuaire et une personne morale du même nom, que leurs SIREN ne contredisent pas.
    private bool SameLegalUnit(int[][] pair) => pair.Length == 2 && pair.Count(g => mentions[g[0]].Identifiers[0].Authority == "siren") == 1
        && pair.SelectMany(g => g).SelectMany(i => mentions[i].Identifiers).Where(n => n.Authority == "siren").Distinct().Count() == 1;

    // « Cabinet du ministre » : un nom qu'aucun répertoire ne connaît, dans les actes de plusieurs ministères, désigne plusieurs organismes.
    private IEnumerable<int[]> ByMinistry(int[] same)
    {
        var name = names[same[0]];
        if (mentions[same[0]].Identifiers.Length > 0 || answers[name.Key].Concat(answers[name.Asked]).Any())
            return [same];
        var ministries = same.GroupBy(i => mentions[i].Attributes.GetValueOrDefault(Ministry)).ToArray();
        return ministries.Count(m => m.Key is not null) > 1 ? ministries.Select(m => m.ToArray()) : [same];
    }

    private static string Reason(MentionIdentifier number) => $"même identifiant officiel ({number.Authority} {number.Value})";

    // SIRENE connaît tous les employeurs. Le répertoire des associations complète, quand SIRENE ne connaît pas ce nom.
    private int[] Preferred(int[] found) => found.Where(i => mentions[i].Identifiers[0].Authority != "rna").ToArray() is { Length: > 0 } employers ? employers : found;

    private int Distinct(int[] found) => found.Select(i => mentions[i].Identifiers[0]).Distinct().Count();

    // Deux répertoires donnent deux noms à ce numéro de commune.
    private bool Contradicted(int answer) => IsMunicipality(answer)
        && numbers[mentions[answer].Identifiers[0]].Any(i => i >= cited && mentions[i].Attributes[Asked] != mentions[answer].Attributes[Asked]);

    private static Dictionary<string, string> Territory(Organization mention) => mention.Attributes.Where(a => a.Key is Department or "region").ToDictionary();

    // Un seul organisme du répertoire porte ce nom, avec une nature juridique compatible.
    private void Identify(int[] same)
    {
        var name = names[same[0]] with { Key = acronyms.GetValueOrDefault(names[same[0]].Key, names[same[0]].Key) };
        var form = same.Select(i => names[i].Form).FirstOrDefault(f => f is not null);
        // La réponse à la question précise l'emporte sur celles du même nom dans tout le pays.
        var precise = answers[name.Asked];
        var asked = precise.Any() || name.Place is null ? precise
            : answers[name.Key].Where(i => string.Equals(mentions[i].Attributes.GetValueOrDefault(Department), name.Place, StringComparison.OrdinalIgnoreCase));
        var held = same.Max(s => mentions[s].Held ?? (mentions[s].Attributes.ContainsKey(Seat) ? mentions[s].FirstSeen : null));
        // Un texte officiel, au contraire d'une déclaration, met une majuscule au nom d'une société : « mission économique » n'est pas la société « MISSION ECONOMIQUE ».
        var noun = form is null && same.All(i => mentions[i].Citing is null && !mentions[i].Label.Any(char.IsUpper));
        var found = Preferred([.. asked.Where(i => mentions[i].Attributes.GetValueOrDefault("nature_juridique") is var nature
                && OrgNames.Fits(form, nature) && !(noun && nature?[0] == '5'))])
            .Where(i => !ClosedBefore(mentions[i], held)).ToArray();
        if (Distinct(found) == 1 && !found.Any(i => mentions[i].Attributes.ContainsKey(Partial) || Contradicted(i)))
            groups.Join([.. found, .. same], name.Place is null ? "seul organisme de ce nom dans le répertoire" : "seul organisme de ce nom dans ce département", false);
        else if (found.Length > 0)
            ambiguous[same[0]] = [.. found.Select(i => mentions[i])];
    }

    // Un organisme fermé avant le début de la fonction n'est pas celui où elle est exercée.
    private static bool ClosedBefore(Organization answer, DateOnly? held) =>
        answer.Attributes.GetValueOrDefault(Closed) is { } closed && DateOnly.Parse(closed, CultureInfo.InvariantCulture) < held;

    private OrganizationCard Card(List<int> members)
    {
        var shown = Shown(members);
        var sirens = members.SelectMany(i => mentions[i].Identifiers).Where(i => i.Authority == "siren").Select(i => i.Value).Distinct().Take(2).ToArray();
        var official = members.Any(i => IsOfficial(mentions[i]));
        return new(shown.Label, shown.Kind, sirens is [var siren] ? siren : null, official, [.. members.Order().Select(i => Member(i, members.Count == 1, official))])
        {
            Common = members.All(i => i < cited && names[i].Common), Ambiguous = members.Any(ambiguous.ContainsKey),
            Candidates = [.. members.SelectMany(i => ambiguous.GetValueOrDefault(i, []))]
        };
    }

    // Le nom affiché vient d'un répertoire si possible, dans sa dernière édition, sinon du nom daté le plus récent, sinon de l'écriture la plus fréquente.
    private Organization Shown(List<int> members)
    {
        var writings = members.GroupBy(i => mentions[i].Label).ToDictionary(g => g.Key, g => g.Count());
        return members.Where(i => i < cited).Select(i => mentions[i])
            .OrderByDescending(m => IsListed(m.Identifiers.FirstOrDefault()?.Authority) ? m.LastSeen : default).ThenByDescending(m => m.Identifiers.Length > 0)
            .ThenByDescending(m => m.Attributes.GetValueOrDefault("depuis"), StringComparer.Ordinal).ThenByDescending(m => writings[m.Label])
            .ThenBy(m => m.Label, StringComparer.Ordinal).First();
    }

    private OrganizationMember Member(int i, bool alone, bool official)
    {
        var mention = mentions[i];
        // Le numéro du registre européen ne dit pas quelle personne morale c'est : seul le nom rattache l'inscrit à un organisme identifié.
        var named = official && IsRegistered(mention);
        var guessed = mention.Attributes.TryGetValue(Guessed, out var origin);
        string?[] reasons = [named ? "rattaché par le nom, sans numéro officiel commun" : groups.Reason(i), guessed ? $"déduit de la {origin}" : null];
        return new(mention, !guessed && !named && (alone || groups.IsEstablished(i) || mention.Identifiers.Length > 0), [.. reasons.OfType<string>()]);
    }
}
