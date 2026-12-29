using System.Text.RegularExpressions;

namespace Demotrack.Core.Build;

// Les annonces légales confirment une fonction déclarée : même société, même nom, date compatible. Elles n'en créent aucune. Fonction pure.
internal static partial class Notices
{
    internal const string Kind = "annonce légale";
    internal static readonly string[] Kinds = ["direction", "activité professionnelle"];

    // Une composition publiée vaut un peu avant et un peu après le mandat déclaré.
    private const int Margin = 365;

    // Name : prénom et nom de la fiche, dans toutes ses écritures.
    internal static Episode[] Confirm(IReadOnlyList<Episode> episodes, IEnumerable<Fact> facts, Func<Guid, string?> siren,
        Func<Guid, IEnumerable<(string Given, string Family)>> names)
    {
        var notices = facts.Where(f => f.Kind == Kind).Select(f => (Fact: f, On: DateOnly.ParseExact(f.Attributes["publié_le"], "yyyy-MM-dd"), Parts: Parts(f.Excerpt)))
            .OrderBy(n => n.On).ThenBy(n => n.Fact.Id).ToLookup(n => n.Fact.Attributes["siren"]);
        return [.. episodes.Select(episode =>
        {
            if (!Kinds.Contains(episode.Kind) || episode.Org is not { } org || siren(org) is not { } number || !notices.Contains(number))
                return episode;
            var written = names(episode.Person).SelectMany(n => new[] { $" {Plain(n.Family)} {Plain(n.Given)} ", $" {Plain(n.Given)} {Plain(n.Family)} " }).Distinct().ToArray();
            var found = notices[number].Where(n => Covers(episode, n.On)).Select(n => (n.Fact, Part: n.Parts.FirstOrDefault(p => written.Any(p.Plain.Contains)).Text))
                .Where(n => n.Part is not null).ToArray();
            // La première et la dernière suffisent.
            return found is [] ? episode : episode with
            {
                Proofs = [.. episode.Proofs, .. new[] { found[0], found[^1] }.DistinctBy(n => n.Fact.Id)
                    .Select(n => new Proof(n.Fact with { Excerpt = n.Part! }, ["personne", "organisme"], true))]
            };
        })];
    }

    // Le premier prénom, avec le nom de naissance et le nom d'usage.
    internal static IEnumerable<(string Given, string Family)> Names(Person person) =>
        person.GivenNames.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is not { } given ? []
            : new[] { person.FamilyName, person.UsageName }.OfType<string>().Where(n => n.Length > 0).Select(family => (given, family));

    private static bool Covers(Episode episode, DateOnly on) =>
        episode.Start?.IsAfter(new(null, on.AddDays(Margin), "day")) != true && (episode.End is not { } end || !new When(null, on.AddDays(-Margin), "day").IsAfter(end));

    // « Administrateur : X représenté par BIHL (Pierre, Jean) ; … » : une personne par morceau, une virgule entre parenthèses sépare des prénoms.
    private static (string Text, string Plain)[] Parts(string administration) =>
        [.. Separator().Split(administration).Select(p => p.Trim()).Where(p => p.Length > 0).Select(p => (p, $" {Plain(p)} "))];

    // « Jean-Paul » reste un seul prénom : il ne confirme pas « Jean ».
    private static string Plain(string text) => Build.Names.Label(Hyphen().Replace(text, ""));

    [GeneratedRegex(@";|,(?![^()]*\))|\set\s(?=par\s|\p{Lu}{2})")]
    private static partial Regex Separator();

    [GeneratedRegex(@"(?<=\p{L})-(?=\p{L})")]
    private static partial Regex Hyphen();
}
