namespace Demotrack.Core.Build;

// Une date telle que la pièce la donne : sa valeur brute, son premier jour possible et sa précision.
internal sealed record When(string? Raw, DateOnly On, string Precision)
{
    private DateOnly Last => Precision switch { "year" => new(On.Year, 12, 31), "month" => new DateOnly(On.Year, On.Month, 1).AddMonths(1).AddDays(-1), _ => On };
    private DateOnly First => Precision switch { "year" => new(On.Year, 1, 1), "month" => new(On.Year, On.Month, 1), _ => On };

    internal bool Meets(When other) => First <= other.Last && other.First <= Last;
    internal bool Within(When other, int days) => First <= other.Last.AddDays(days) && other.First <= Last.AddDays(days);
    internal bool IsAfter(When other) => First > other.Last;
    internal int Rank => Precision switch { "day" => 0, "month" => 1, _ => 2 };
}

internal sealed record Proof(Fact Fact, string[] Proves, bool Established);

// Une fonction exercée par une personne, et tout ce qui l'atteste.
// FirstSeen et LastSeen : la première et la dernière date où une pièce dit que la fonction est exercée.
internal sealed record Episode(Guid Id, Guid Person, Guid? Org, Guid? Other, string Kind, string Title, When? Start, When? End,
    DateOnly FirstSeen, DateOnly LastSeen, bool Established, Proof[] Proofs);

// Un fait rattaché à ses fiches. Acts : l'acte dont il vient, ou ceux qu'il cite.
internal sealed record Placed(Fact Fact, Guid Person, bool Established, Guid? Org, string? OrgLabel, Guid? Other, IReadOnlyList<string> Acts, string? Ministry)
{
    // La pièce ne nomme pas l'organisme : il manque, ou il est déduit de la fonction.
    internal bool Deduced { get; init; }
    internal bool Unnamed => Org is null || Deduced;
    internal string Function { get; } = Candidate.Comparable(Fact.Title ?? Fact.Kind);
    internal When? Start => Fact.StartsOn is { } on ? new(Fact.StartsRaw, on, Fact.StartsPrecision!) : null;
    internal When? End => Fact.EndsOn is { } on ? new(Fact.EndsRaw, on, Fact.EndsPrecision!) : null;
    // La date de l'acte : elle situe une nomination sans date d'effet, sans jamais en tenir lieu.
    internal When? Signed => Day(Fact, "signé_le") ?? Day(Fact, "publié_le");
    internal bool EndsOffice => Fact.Attributes.GetValueOrDefault("mesure") == "fin de fonctions";

    // Un rendez-vous, une audition ou un déport ne commence ni ne termine rien : il dit que la fonction était exercée ce jour-là.
    internal bool Attests => Start is null && End is null && Signed is not null
        && Fact.Attributes.GetValueOrDefault("mesure") is ("rendez-vous" or "audition" or "décret de déport");

    // Un acte ou une déclaration vaut pour sa date. Une ligne d'annuaire vaut tant qu'elle y reste.
    private DateOnly? Stated => (Signed ?? Day(Fact, "déclaré_le"))?.On;
    internal DateOnly FirstSeen => Stated ?? Fact.FirstSeen;
    internal DateOnly LastSeen => Stated ?? Fact.LastSeen;

    // Un fait sans aucune date dit que la fonction était exercée le jour où la pièce l'énonce.
    internal When? Held => Start is null && End is null && Signed is null ? Day(Fact, "déclaré_le") ?? new(null, Fact.FirstSeen, "day") : null;

    // Une ligne datée et sans fin, que sa source tient à jour, dit que la fonction est encore exercée. Une case vide dans une déclaration ne dit rien.
    internal When? Ongoing => Start is not null && End is null && Stated is null ? new(null, Fact.LastSeen, "day") : null;

    private static When? Day(Fact fact, string name) => DateOnly.TryParseExact(fact.Attributes.GetValueOrDefault(name), "yyyy-MM-dd", out var on) ? new(null, on, "day") : null;
}

// Réunit les faits d'une fiche qui ont le même organisme et la même fonction, sauf si leurs dates se contredisent.
// Dans le doute, deux épisodes. Fonction pure.
internal static class Episodes
{
    internal static Episode[] Build(IEnumerable<Placed> facts) =>
        [.. facts.GroupBy(f => f.Person).OrderBy(g => g.Key).SelectMany(ForPerson).Select(Assemble).OrderBy(e => e.Id)];

    private static List<List<Placed>> ForPerson(IEnumerable<Placed> person)
    {
        var facts = person.ToArray();
        var episodes = new List<List<Placed>>();
        var older = new List<(Placed Old, Placed Current)>();
        foreach (var group in facts.GroupBy(f => (f.Org, f.Function, f.Deduced)))
        {
            // Un enregistrement corrigé par sa source : seule la dernière version donne ses dates.
            var versions = group.GroupBy(f => (f.Fact.Source, f.Fact.Key))
                .Select(v => v.OrderByDescending(f => f.Fact.LastSeen).ThenByDescending(f => f.Fact.FirstSeen).ThenBy(f => f.Fact.Id).ToArray()).ToArray();
            older.AddRange(versions.SelectMany(v => v.Skip(1).Select(old => (old, v[0]))));

            var same = new List<List<Placed>>();
            foreach (var fact in versions.Select(v => v[0]).OrderBy(f => f.EndsOffice).ThenBy(f => f.Start?.Rank ?? 3).ThenBy(f => f.Start?.On)
                .ThenBy(f => f.End?.Rank ?? 3).ThenBy(f => f.End?.On ?? f.Signed?.On).ThenBy(f => f.Fact.Id))
                if ((fact.EndsOffice ? Ended(same, fact) : Attested(same, fact, facts) ?? Matching(same, fact)) is { } episode)
                    episode.Add(fact);
                else
                    same.Add([fact]);
            episodes.AddRange(same);
        }
        JoinCitedActs(episodes);
        JoinSameStart(episodes);
        foreach (var (old, current) in older)
            episodes.First(e => e.Contains(current)).Add(old with { Fact = old.Fact with { StartsOn = null, EndsOn = null } });
        return episodes;
    }

    // Le seul épisode que ce fait ne contredit pas. Plusieurs possibles : aucun.
    private static List<Placed>? Matching(List<List<Placed>> episodes, Placed fact) =>
        episodes.Where(e => e.All(f => !Contradicts(f, fact)) && (!fact.Unnamed || e.Any(f => f.Start is not null && fact.Start is not null || SameAct(f, fact))))
            .Take(2).ToArray() is [var only] ? only : null;

    // Une pièce qui atteste la fonction un jour donné prolonge la période déjà connue. Pas si elle la contredit, ni si la personne a tenu un autre poste entre-temps.
    private static List<Placed>? Attested(List<List<Placed>> episodes, Placed fact, Placed[] person)
    {
        if (fact is not { Attests: true, Deduced: true, Org: not null })
            return null;
        var possible = episodes.Where(e => (e.All(f => f.Attests) || e.Any(f => f.Start is not null)) && !e.Any(f => Contradicts(f, fact) || Before(f, fact))
            && !LeftBetween(e, fact, person)).ToArray();
        return possible is [var only] ? only : possible.Where(e => e.All(f => f.Attests)).ToArray() is [var alone] ? alone : null;
    }

    private static bool Before(Placed dated, Placed fact) => dated.End is { } end && fact.Signed!.IsAfter(end) || dated.Start is { } start && start.IsAfter(fact.Signed!);

    // Un autre poste du même rang (ministre, directeur) dans un autre organisme. Deux façons d'écrire le même poste ne comptent pas.
    private static bool LeftBetween(List<Placed> episode, Placed fact, Placed[] person)
    {
        var day = fact.Signed!.On;
        var last = episode.Max(f => Began(f)?.On is { } on && on <= day ? on : default);
        return person.Any(p => p is { Unnamed: true, Org: not null } && p.Org != fact.Org && Began(p) is { } began && began.On > last && began.On < day
            && p.Function.Split(' ')[0] == fact.Function.Split(' ')[0]
            && !p.Function.Contains(fact.Function, StringComparison.Ordinal) && !fact.Function.Contains(p.Function, StringComparison.Ordinal));
    }

    // Une fin de fonctions termine la dernière nomination qui la précède, si aucune fin n'est déjà attestée.
    private static List<Placed>? Ended(List<List<Placed>> episodes, Placed end) =>
        episodes.Where(e => !e.Any(f => f.EndsOffice || f.End is not null || Contradicts(f, end))
                && e.Any(f => Began(f) is { } began && Until(end) is { } until && !began.IsAfter(until))
                && e.All(f => f.Ministry is null || end.Ministry is null || f.Ministry == end.Ministry))
            .MaxBy(e => e.Max(f => Began(f)?.On));

    private static When? Began(Placed fact) => fact.Start ?? fact.Signed;
    private static When? Until(Placed fact) => fact.End ?? fact.Signed;
    private static bool SameAct(Placed a, Placed b) => a.Acts.Intersect(b.Acts).Any();

    private static bool Contradicts(Placed a, Placed b) =>
        a.Start is { } start && b.Start is { } other && !start.Meets(other) || a.End is { } end && b.End is { } last && !end.Meets(last)
        || Outside(a, b) || Outside(b, a) || a.Other is { } employer && b.Other is { } another && employer != another;

    private static bool Outside(Placed a, Placed b) =>
        a.End is { } end && (((b.Start ?? b.Held)?.IsAfter(end) ?? false) || (b.Ongoing?.IsAfter(end) ?? false))
        || a.Start is { } start && b.Held is { } held && start.IsAfter(held);

    // Une pièce cite l'acte de nomination sans en reprendre les mots. C'est la même fonction si l'acte contient son intitulé
    // et au moins la moitié des autres mots de son organisme. Chacun doit être le meilleur choix de l'autre.
    private static void JoinCitedActs(List<List<Placed>> episodes)
    {
        var pairs = (from citing in episodes where !citing[0].Unnamed && citing.Any(f => f.Acts.Count > 0)
                     from act in episodes where act[0].Unnamed && citing.Any(c => act.Any(a => SameAct(a, c))) && !citing.Any(c => act.Any(a => Contradicts(a, c)))
                     let share = Share(citing[0], act[0]) where share >= 0.5 select (citing, act, share)).ToArray();
        foreach (var (citing, act, share) in pairs.Where(p => pairs.Count(o => (o.citing == p.citing || o.act == p.act) && o.share >= p.share) == 1))
            Join(episodes, citing, act);
    }

    // Une pièce qui ne nomme pas l'organisme à part (« ministre de l'intérieur ») dit la même fonction que celle qui a commencé
    // au même moment, si l'une et l'autre emploient les mêmes mots : deux sur trois, tous et rien d'autre que l'organisme si l'autre n'est située
    // que par sa signature. Entre plusieurs candidates
    // du même organisme, celle au début le plus précis, puis le plus proche. Entre plusieurs organismes, celui déduit de la fonction, sinon aucun.
    // Un acte déjà réuni à une ligne d'annuaire sans date suit la même règle, dans son seul organisme.
    private static void JoinSameStart(List<List<Placed>> episodes)
    {
        foreach (var bare in episodes.Where(e => e[0].Unnamed || e.All(f => f.Start is null) && e.Any(f => f.Signed is not null && !f.EndsOffice))
            .OrderBy(e => e.Min(f => f.Fact.Id)).ToArray())
        {
            var found = (from named in episodes
                         where named != bare && (bare[0].Org is null || !named[0].Unnamed && (bare[0].Unnamed || named[0].Org == bare[0].Org))
                             && named.Any(n => bare.Any(b => StartTogether(n, b))) && !named.Any(n => bare.Any(b => Contradicts(n, b)))
                         let dated = named.Any(n => n.Start is not null)
                         let words = named[0].Function == bare[0].Function ? 1 : Covered(bare[0], named[0]) < (dated ? 2 / 3.0 : 1) ? -1 : Share(named[0], bare[0])
                         let share = words + (named[0].Org is { } org && org == bare[0].Org ? 1 : 0) where share >= 0.5 && (dated || words >= 0.5) select (named, share)).ToArray();
            if (found.Where(f => f.share == found.Max(o => o.share)).GroupBy(f => f.named[0].Org).ToArray() is [var same])
                Join(episodes, found.Where(f => f.named[0].Org == same.Key).MinBy(f => Nearest(f.named, bare)).named, bare);
        }
    }

    // Le début le plus précis, puis le plus proche.
    private static (int, int, Guid) Nearest(List<Placed> named, List<Placed> bare) =>
        named.Where(n => Began(n) is not null).Min(n => (n.Start?.Rank ?? 3, Far(Began(n)!.On, bare), n.Fact.Id));

    private static int Far(DateOnly start, List<Placed> bare) => bare.Min(b => Began(b) is { } began ? Math.Abs(began.On.DayNumber - start.DayNumber) : int.MaxValue);

    // Un acte de nomination est signé au plus un mois avant ou après la prise de fonctions. Sans date d'effet, sa signature la situe.
    private static bool StartTogether(Placed named, Placed bare) => !named.EndsOffice && !bare.EndsOffice && Began(named) is { } start && Began(bare) is { } other
        && start.Within(other, named.Start is null || bare.Start is null ? 31 : 0);

    private static void Join(List<List<Placed>> episodes, List<Placed> kept, List<Placed> joined)
    {
        kept.AddRange(joined);
        episodes.Remove(joined);
    }

    private static double Share(Placed citing, Placed act)
    {
        var (title, text) = (citing.Function.Split(' '), act.Function.Split(' ').ToHashSet());
        var rest = Candidate.Comparable(citing.OrgLabel ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(title).ToArray();
        return rest.Length == 0 || !title.All(text.Contains) ? 0 : (double)rest.Count(text.Contains) / rest.Length;
    }

    // La part des mots de la pièce qui se retrouvent dans l'intitulé ou l'organisme de l'autre.
    private static double Covered(Placed bare, Placed named)
    {
        var words = bare.Function.Split(' ').Distinct().ToArray();
        return (double)words.Intersect($"{named.Function} {Candidate.Comparable(named.OrgLabel ?? "")}".Split(' ')).Count() / words.Length;
    }

    private static Episode Assemble(List<Placed> facts)
    {
        var ordered = facts.OrderBy(f => f.Org is null).ThenBy(f => f.Deduced).ThenBy(f => f.Start?.Rank ?? 3).ThenBy(f => f.Fact.Id).ToArray();
        var shown = ordered[0];
        return new(Ids.From("épisode", facts.Min(f => f.Fact.Id).ToString()), shown.Person, shown.Org, ordered.Select(f => f.Other).FirstOrDefault(o => o is not null),
            shown.Fact.Kind, shown.Fact.Title ?? shown.Fact.Kind,
            Best(f => f.Start), Best(f => f.End), facts.Min(f => f.FirstSeen), facts.Max(f => f.LastSeen), facts.Any(f => f.Established),
            [.. ordered.Select(f => new Proof(f.Fact, [.. Proves(f)], f.Established))]);

        When? Best(Func<Placed, When?> date) => ordered.Select(date).OfType<When>().OrderBy(d => d.Rank).ThenBy(d => d.On).FirstOrDefault();
    }

    private static IEnumerable<string> Proves(Placed fact)
    {
        yield return "personne";
        yield return "fonction";
        if (!fact.Unnamed)
            yield return "organisme";
        if (fact.Fact.StartsOn is not null)
            yield return "début";
        if (fact.Fact.EndsOn is not null || fact.EndsOffice)
            yield return "fin";
    }
}
