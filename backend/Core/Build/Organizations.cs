using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Une mention d'organisme dans sa fiche. Seul un identifiant officiel ou une décision manuelle l'établit.
internal sealed record OrganizationMember(Organization Mention, bool Established, string[] Reasons);

// Une fiche d'organisme. Identified est faux pour un simple libellé, qu'aucune source n'identifie.
internal sealed record OrganizationCard(string Name, string? Kind, string? Siren, bool Identified, OrganizationMember[] Members);

// Réunit les mentions d'organismes : même identifiant, puis même nom. Fonction pure.
internal static class Organizations
{
    // Les répertoires où deux numéros désignent toujours deux organismes. Ailleurs, un même ministère change de numéro à chaque législature.
    private static readonly string[] Registries = ["dila", "siren", "insee:COMM", "insee:DEP", "insee:REG"];

    internal static OrganizationCard[] Build(IReadOnlyList<Organization> mentions, Overrides overrides)
    {
        mentions = [.. mentions.OrderBy(m => m.Id)];
        var index = mentions.Select((m, i) => (m.Id, i)).ToDictionary(m => m.Id, m => m.i);
        var of = mentions.Select((_, i) => new List<int> { i }).ToArray();
        var reasons = new string?[mentions.Count];
        var established = new bool[mentions.Count];
        var separated = Known(overrides.Separated).SelectMany(p => new[] { p, (First: p.Second, Second: p.First) }).ToLookup(p => p.First, p => p.Second);

        foreach (var (first, second) in Known(overrides.Joined))
            Join([first, second], "décision manuelle", true);
        // Le premier identifiant est le plus précis : deux services au même SIREN restent deux fiches.
        foreach (var same in Enumerable.Range(0, mentions.Count).Where(i => mentions[i].Identifiers.Length > 0).GroupBy(i => mentions[i].Identifiers[0]))
            Join([.. same], $"même identifiant officiel ({same.Key.Authority} {same.Key.Value})", true);

        var names = mentions.Select(m => OrgNames.Read(m.Label)).ToArray();
        var acronyms = OrgNames.Acronyms(names);
        foreach (var same in Enumerable.Range(0, mentions.Count).GroupBy(i => (Key: acronyms.GetValueOrDefault(names[i].Key, names[i].Key), names[i].Place)).Where(g => g.Key.Key.Length > 0)
            .SelectMany(g => g.Where(i => names[i].Form is not null).GroupBy(i => names[i].Form).Count() > 1 ? g.GroupBy(i => names[i].Form).Select(f => f.ToArray()) : [[.. g]]))
        {
            var reason = same.Select(i => Names.Label(mentions[i].Label)).Distinct().Count() == 1 ? "même libellé" : "même nom, écrit autrement";
            var labels = same.ToLookup(i => mentions[i].Identifiers.FirstOrDefault()?.Authority);
            var groups = labels.Where(g => !Registries.Contains(g.Key)).Select(g => g.ToArray())
                .Concat(labels.Where(g => Registries.Contains(g.Key)).SelectMany(g => g.GroupBy(i => mentions[i].Identifiers[0].Value).Select(v => v.ToArray()))).ToArray();
            foreach (var group in groups)
                Join(group, reason, false);
            // Plusieurs organismes portent ce libellé : rien ne dit lequel est cité.
            var identified = groups.Where(g => mentions[g[0]].Identifiers.Length > 0).ToArray();
            if (identified.Count(g => Registries.Contains(mentions[g[0]].Identifiers[0].Authority)) < 2
                && identified.GroupBy(g => mentions[g[0]].Kind).All(kind => kind.Count() == 1))
                Join([.. groups.OrderByDescending(g => mentions[g[0]].Identifiers.Length > 0).SelectMany(g => g)], reason, false);
        }
        return [.. of.Distinct().Select(Card)];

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
                    (reasons[linked], established[linked]) = (reasons[linked] ?? reason, established[linked] || certain);
            }
        }

        OrganizationCard Card(List<int> members)
        {
            // Le nom affiché vient d'un répertoire si possible, sinon de l'écriture la plus fréquente.
            var writings = members.GroupBy(i => mentions[i].Label).ToDictionary(g => g.Key, g => g.Count());
            var shown = members.Select(i => mentions[i]).OrderByDescending(m => Registries.Contains(m.Identifiers.FirstOrDefault()?.Authority))
                .ThenByDescending(m => m.Identifiers.Length > 0).ThenByDescending(m => writings[m.Label]).ThenBy(m => m.Label, StringComparer.Ordinal).First();
            var sirens = members.SelectMany(i => mentions[i].Identifiers).Where(i => i.Authority == "siren").Select(i => i.Value).Distinct().Take(2).ToArray();
            return new(shown.Label, shown.Kind, sirens is [var siren] ? siren : null, members.Any(i => mentions[i].Identifiers.Length > 0),
                [.. members.Order().Select(i => new OrganizationMember(mentions[i], members.Count == 1 || established[i] || mentions[i].Identifiers.Length > 0,
                    reasons[i] is { } reason ? [reason] : []))]);
        }
    }
}
