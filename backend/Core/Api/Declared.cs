using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Sources;

namespace Demotrack.Core.Api;

// Un parcours publié par un site officiel déclare des dates ; un acte du Journal officiel les atteste. Quand les deux se contredisent, l'acte l'emporte et les deux restent visibles.
internal static class Declared
{
    internal const string Situation = "date déclarée";
    internal const string Beginning = "début", Ending = "fin";
    // Au-delà, deux fonctions du même nom sont deux passages au même poste.
    private const int MostDays = 730;
    // Un acte sans date d'effet est signé au plus un mois avant ou après elle.
    private const int Signing = 31;
    private const double SameOffice = 0.6;
    private static readonly HashSet<string> Notices = [.. Registry.Sources.OfType<Biographies>().Select(s => s.Name)];
    private static readonly string Acts = new Jorf().Name;

    // Une date donnée par un acte. Signed : l'acte n'a pas de date d'effet, c'est celle de sa signature.
    private sealed record Attested(EpisodeShown Episode, When Date, bool Signed)
    {
        internal bool Of(EpisodeShown episode) => Episode.Id == episode.Id;
        private int Margin => Signed ? Signing : 0;
        internal bool Agrees(When declared) => Date.Within(declared, Margin);
        internal int Far(When declared) => Math.Abs(Date.On.DayNumber - declared.On.DayNumber);
        internal OverruledShown Against(string side, DateShown? declared) => new(side, new(Date.Raw, Date.On, Date.Precision), Signed, declared);
    }

    // Le début n'est connu que par des parcours publiés. Les autres pièces peuvent montrer la fonction sans la dater.
    internal static bool Only(IEnumerable<ProofShown> proofs) => Only(proofs, Beginning);

    private static bool Only(IEnumerable<ProofShown> proofs, string side) => Dating(proofs, side).Any() && Dating(proofs, side).All(p => Notices.Contains(p.Source));

    // Les pièces qui donnent cette date. Une fin de fonctions sans date d'effet dit la fin, sans la dater.
    private static IEnumerable<ProofShown> Dating(IEnumerable<ProofShown> proofs, string side) => proofs.Where(p => p.Proves.Contains(side) && (side == Beginning || p.EndSigned is null));

    // Chaque fonction qu'un acte contredit porte la date que donne l'acte, et se range juste après la sienne.
    internal static EpisodeShown[] Settle(EpisodeShown[] episodes)
    {
        var (begun, ended) = (Attest(episodes, Beginning), Attest(episodes, Ending));
        var settled = episodes.Select(e => Settle(e, begun, ended)).ToArray();
        return [.. settled.Where(s => s.Act is null).SelectMany(s => settled.Where(o => o.Act == s.Episode.Id).Select(o => o.Episode).Prepend(s.Episode))];
    }

    // Act : l'autre fonction, attestée par un acte, après laquelle celle-ci se range.
    private static (EpisodeShown Episode, Guid? Act) Settle(EpisodeShown episode, Attested[] begun, Attested[] ended)
    {
        var start = Only(episode.Proofs, Beginning) && episode.Start is { } from ? Contradicting(episode, Read(from), begun, Starts) : null;
        var end = Only(episode.Proofs, Ending) && episode.End is { } to ? Contradicting(episode, Read(to), ended, a => Ends(episode, a, begun)) : null;
        // Un même poste réunit déjà le parcours et l'acte : la date déclarée quitte la période et reste dite à côté.
        OverruledShown?[] told = [Tell(start, Beginning, episode.Start), Tell(end, Ending, episode.End)];
        return (episode with
        {
            Overruled = [.. told.OfType<OverruledShown>()],
            Situations = start?.Of(episode) == true ? [.. episode.Situations.Where(s => s != Situation)] : episode.Situations,
            Start = start?.Of(episode) == true ? null : episode.Start, End = end?.Of(episode) == true ? null : episode.End
        }, new[] { start, end }.FirstOrDefault(a => a?.Of(episode) == false)?.Episode.Id);

        OverruledShown? Tell(Attested? act, string side, DateShown? declared) => act?.Against(side, act.Of(episode) ? declared : null);

        // Terminée avant l'acte : c'était un passage précédent. Signé avant le début déclaré, un acte sans date d'effet ne le contredit pas.
        bool Starts(Attested act) => (episode.End is not { } end || end.On >= act.Date.On) && !(act.Signed && !act.Agrees(Read(episode.Start!)) && Read(episode.Start!).IsAfter(act.Date));
    }

    // L'acte le plus proche pour la même fonction, si aucun n'est d'accord avec la date déclarée. Celui qui atteste ce même poste d'abord.
    private static Attested? Contradicting(EpisodeShown episode, When declared, Attested[] acts, Func<Attested, bool> comparable)
    {
        var same = acts.Where(a => (a.Of(episode) || Close(a.Episode.Title, episode.Title) >= SameOffice && a.Far(declared) <= MostDays) && comparable(a)).ToArray();
        return same.Any(a => a.Agrees(declared)) ? null : same.OrderBy(a => !a.Of(episode)).ThenBy(a => a.Far(declared)).FirstOrDefault();
    }

    // La fin que donne l'acte est celle du même passage : il a commencé avant la fin déclarée, s'est terminé après le début déclaré,
    // et aucun autre acte ne reprend ensuite la même fonction.
    private static bool Ends(EpisodeShown episode, Attested act, Attested[] begun) => episode.End is { } end && (episode.Start is not { } start || !Read(start).IsAfter(act.Date))
        && (act.Episode.Start is not { } began || began.On <= end.On)
        && !begun.Any(b => !b.Of(act.Episode) && b.Date.On >= act.Date.On && b.Date.On <= end.On && Close(b.Episode.Title, episode.Title) >= SameOffice);

    // La date que les actes donnent à chaque fonction, à défaut leur signature.
    private static Attested[] Attest(EpisodeShown[] episodes, string side) => [.. episodes.Select(e =>
        (side == Beginning ? e.Start : e.End) is { } date && Dating(e.Proofs, side).Any(p => p.Source == Acts) ? new Attested(e, Read(date), false)
        : e.Proofs.Where(p => p.Source == Acts).Select(p => side == Beginning ? p.StartSigned : p.EndSigned).Min() is { } signed ? new Attested(e, new(null, signed, "day"), true) : null).OfType<Attested>()];

    private static When Read(DateShown date) => new(date.Raw, date.On, date.Precision);

    // La part des mots communs à deux intitulés.
    private static double Close(string one, string other)
    {
        var (a, b) = (Words(one), Words(other));
        return a.Count == 0 || b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / Math.Max(a.Count, b.Count);
    }

    private static HashSet<string> Words(string title) => [.. Names.Label(title).Split(' ').Where(w => w.Length > 3)];
}
