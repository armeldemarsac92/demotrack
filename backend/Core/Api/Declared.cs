using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Sources;

namespace Demotrack.Core.Api;

// Un parcours publié par un site officiel déclare des dates ; un acte du Journal officiel les atteste. Quand les deux se contredisent, l'acte l'emporte et les deux restent visibles.
internal static class Declared
{
    internal const string Situation = "date déclarée";
    // Au-delà, deux fonctions du même nom sont deux passages au même poste.
    private const int MostDays = 730;
    private const double SameOffice = 0.6;
    private static readonly HashSet<string> Notices = [.. Registry.Sources.OfType<Biographies>().Select(s => s.Name)];
    private static readonly string Acts = new Jorf().Name;

    // Le début n'est connu que par des parcours publiés. Les autres pièces peuvent montrer la fonction sans la dater.
    internal static bool Only(IEnumerable<ProofShown> proofs) => Starting(proofs).Any() && Starting(proofs).All(p => Notices.Contains(p.Source));

    private static IEnumerable<ProofShown> Starting(IEnumerable<ProofShown> proofs) => proofs.Where(p => p.Proves.Contains("début"));

    // Chaque fonction qu'un acte contredit porte le début que donne l'acte, et se range juste après la sienne.
    internal static EpisodeShown[] Settle(EpisodeShown[] episodes)
    {
        var acts = episodes.Where(e => e.Start is not null && Starting(e.Proofs).Any(p => p.Source == Acts)).ToArray();
        var settled = episodes.ToDictionary(e => e.Id, e => Contradicting(e, acts));
        return [.. episodes.Where(e => settled[e.Id] is null).SelectMany(e =>
            episodes.Where(o => settled[o.Id]?.Id == e.Id).Select(o => o with { Overruled = e.Start }).Prepend(e))];
    }

    // L'acte le plus proche pour la même fonction, si aucun n'est d'accord avec la date déclarée.
    private static EpisodeShown? Contradicting(EpisodeShown declared, EpisodeShown[] acts)
    {
        if (declared.Start is not { } start || !Only(declared.Proofs))
            return null;
        var same = acts.Where(a => Close(a.Title, declared.Title) >= SameOffice && Math.Abs(a.Start!.On.DayNumber - start.On.DayNumber) <= MostDays
            // Terminée avant l'acte : c'était un passage précédent.
            && (declared.End is not { } end || end.On >= a.Start.On)).ToArray();
        return same.Any(a => a.Start!.On <= Last(start) && Last(a.Start) >= start.On) ? null : same.MinBy(a => Math.Abs(a.Start!.On.DayNumber - start.On.DayNumber));
    }

    private static DateOnly Last(DateShown date) =>
        (date.Precision switch { "year" => date.On.AddYears(1), "month" => date.On.AddMonths(1), _ => date.On.AddDays(1) }).AddDays(-1);

    // La part des mots communs à deux intitulés.
    private static double Close(string one, string other)
    {
        var (a, b) = (Words(one), Words(other));
        return a.Count == 0 || b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / Math.Max(a.Count, b.Count);
    }

    private static HashSet<string> Words(string title) => [.. Names.Label(title).Split(' ').Where(w => w.Length > 3)];
}
