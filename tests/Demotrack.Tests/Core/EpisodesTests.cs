using System.Globalization;
using Demotrack.Core;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class EpisodesTests
{
    private static readonly Guid Someone = Guid.NewGuid(), Archives = Guid.NewGuid();
    private int count;

    [Fact]
    public void ADirectoryPostAndItsActAreOneEpisode()
    {
        var episode = Assert.Single(Episodes.Build([Directory("Directrice", "Direction des archives", "ACTE1"),
            Act("chef de service, pour exercer les fonctions de directeur des archives", "ACTE1", "2024-03-02", starts: "2024-04-01"),
        ]));
        Assert.Equal(("Directrice", Archives, new DateOnly(2024, 4, 1), null), (episode.Title, episode.Org!.Value, episode.Start!.On, episode.End));
        Assert.Equal([["personne", "fonction", "organisme"], ["personne", "fonction", "début"]], episode.Proofs.Select(p => p.Proves));
    }

    [Theory]
    // L'annuaire cite parfois l'acte d'une autre fonction, ou l'acte nomme ailleurs.
    [InlineData("ministre des solidarités")]
    [InlineData("directeur du budget")]
    public void ACitedActAboutAnotherOfficeStaysApart(string office) =>
        Assert.Equal(2, Episodes.Build([Directory("Directeur", "Direction des archives", "ACTE1"), Act(office, "ACTE1", "2024-03-02")]).Length);

    [Fact]
    public void WhenTheActNamesTwoOfficesTheClosestIsChosen()
    {
        var episodes = Episodes.Build([Directory("Directeur adjoint", "Cabinet du ministre du travail", "ACTE1"),
            Act("directeur adjoint du cabinet du ministre de la culture", "ACTE1", "2024-03-02"), Act("directeur adjoint du cabinet du ministre du travail", "ACTE1", "2024-03-02")]);
        Assert.Equal(["directeur adjoint du cabinet du ministre du travail"], Assert.Single(episodes, e => e.Proofs.Length == 2).Proofs.Skip(1).Select(p => p.Fact.Title!));
        Assert.Equal(2, episodes.Length);
    }

    [Fact]
    public void ALineGoneFromTheDirectoryNeverEndsTheOffice()
    {
        var post = Directory("Directeur", "Direction des archives", "ACTE1");
        var gone = post with { Fact = post.Fact with { FirstSeen = new(2020, 1, 1), LastSeen = new(2021, 6, 1) } };
        var episode = Assert.Single(Episodes.Build([gone]));
        Assert.Equal((null, null, new DateOnly(2021, 6, 1)), (episode.Start, episode.End, episode.LastSeen));
        Assert.DoesNotContain("fin", Assert.Single(episode.Proofs).Proves);
    }

    [Fact]
    public void TheMostPreciseDateIsKeptAndDatesThatDisagreeSeparate()
    {
        var facts = new[] { At("Député", "2017", null, declared: "2018-01-10"), At("Députée", "2017-06-18", "2022-06"), At("Député", "2017-06", "2022-06-21"), At("Député", "2022-06-22", null) };
        var episodes = Episodes.Build(facts).OrderBy(e => e.Start!.On).ToArray();
        Assert.Equal([("2017-06-18", "2022-06-21", 3), ("2022-06-22", null, 1)], episodes.Select(e => (e.Start!.Raw, e.End?.Raw, e.Proofs.Length)));
        // L'ordre reçu ne compte pas.
        Assert.Equal(episodes.Select(e => e.Id), Episodes.Build(facts.Reverse()).OrderBy(e => e.Start!.On).Select(e => e.Id));
    }

    // La fin de fonctions, comme l'annuaire, ne dit pas auprès de quel ministre. Le même poste auprès d'un autre ministre est une autre fonction.
    [Fact]
    public void AnAdviserLeavesTheMinisterTheyWorkedFor()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Placed[] facts = [Act("conseillère presse", "ACTE1", "2020-07-07", "2020-07-07") with { Org = Archives, Other = first }, Act("conseillère presse", "ACTE2", "2021-03-01", ends: "2021-03-01", ending: true) with { Org = Archives }];
        var episode = Assert.Single(Episodes.Build(facts));
        Assert.Equal((first, new DateOnly(2020, 7, 7), new DateOnly(2021, 3, 1)), (episode.Other!.Value, episode.Start!.On, episode.End!.On));
        Assert.Equal([first, second], Episodes.Build([facts[0] with { Fact = facts[0].Fact with { StartsOn = null } }, facts[0] with { Other = second, Fact = facts[0].Fact with { Id = Guid.NewGuid(), Key = "ACTE3", StartsOn = null } }])
            .Select(e => e.Other!.Value).OrderBy(o => o == second));
    }

    [Fact]
    public void AnOfficeHeldAfterItsEndIsAnotherEpisode() =>
        Assert.Equal(2, Episodes.Build([At("Directeur", "2010-01-01", "2012-01-01"), Directory("Directeur", "Direction des archives", "ACTE1")]).Length);

    [Fact]
    public void AnActThatEndsAnOfficeClosesTheLastNomination()
    {
        const string office = "conseiller technique au cabinet du ministre";
        var episodes = Episodes.Build([Act(office, "ACTE1", "2005-01-10"), Act(office, "ACTE2", "2010-05-03"),
            Act(office, "ACTE3", "2011-02-01", ends: "2011-01-31", ending: true), Act(office, "ACTE4", "2014-02-01")]);
        // Trois actes de nomination au même intitulé, sans ministre nommé : trois épisodes. Un seul est terminé.
        Assert.Equal(3, episodes.Length);
        var closed = Assert.Single(episodes, e => e.End is not null);
        Assert.Equal(["ACTE2", "ACTE3"], closed.Proofs.Select(p => p.Fact.Key).Order());
        Assert.Null(closed.Start);
    }

    [Fact]
    public void ACorrectedRecordGivesOnlyItsLastDates()
    {
        var before = At("Maire", "2019-03-01", null);
        var after = before with { Fact = before.Fact with { Id = Guid.NewGuid(), StartsRaw = "2020-03-01", StartsOn = new(2020, 3, 1), LastSeen = new(2026, 12, 20) } };
        var episode = Assert.Single(Episodes.Build([before, after]));
        Assert.Equal(("2020-03-01", 2), (episode.Start!.Raw, episode.Proofs.Length));
    }

    [Fact]
    public void AnActJoinsTheOfficeThatStartsWithIt()
    {
        var facts = new[] { Office("Ministre", "2022-05-21", "2022-07-04"), Office("Ministre", "2022-07-05", "2024-01-09"),
            Act("ministre de l'intérieur", "ACTE1", "2022-05-20"), Act("ministre de l'intérieur", "ACTE2", "2022-07-04"), Act("ministre de l'intérieur", "ACTE3", "2025-10-05") };
        // Deux nominations successives au même intitulé restent deux épisodes, et un acte sans fonction au même moment reste seul.
        var episodes = Episodes.Build(facts).OrderBy(e => e.Start is null).ThenBy(e => e.Start?.On).ToArray();
        Assert.Equal(["ACTE1", "ACTE2", "ACTE3"], episodes.Select(e => e.Proofs[^1].Fact.Key));
        Assert.Equal([2, 2, 1], episodes.Select(e => e.Proofs.Length));
        Assert.Equal(episodes.Select(e => e.Id).Order(), Episodes.Build(facts.Reverse()).Select(e => e.Id));
    }

    // Une déclaration de 2024 donne une fin, un registre tenu à jour dit en 2026 que le mandat court encore. Une déclaration de 2025 sans fin ne dit rien.
    [Theory]
    [InlineData(null, null, 2)]
    [InlineData("2025-01-10", null, 1)]
    [InlineData(null, "2024-09-30", 1)]
    public void AnUpToDateRegisterOutweighsADeclaredEnd(string? declared, string? ends, int expected)
    {
        var episodes = Episodes.Build([At("Député", "2024-07-16", ends, declared), At("Député", "2024-07", "2024-09", "2024-09-20")]);
        Assert.Equal(expected, episodes.Length);
        Assert.Equal(expected == 2, episodes.Any(e => e.End is null));
    }

    [Fact]
    public void AmongTwoPeriodsOfTheSameOfficeTheMostPreciseTakesTheAct()
    {
        var episodes = Episodes.Build([Office("Ministre", "2024-12", "2025-10"), Office("Ministre", "2024-12-24", "2025-09-09"), Act("ministre de l'intérieur", "ACTE1", "2024-12-23")]);
        Assert.Equal(["2024-12-24"], episodes.Where(e => e.Proofs.Length == 2).Select(e => e.Start!.Raw));
        Assert.Equal(2, episodes.Length);
    }

    [Theory]
    [InlineData("ministre de l'intérieur", "2022-05", "2024-01", 1)]
    [InlineData("ministre", "2022-05", "2024-01", 1)]
    [InlineData("ministre de l'intérieur", "2022-05", "2024-03", 2)]
    [InlineData("ministre de l'intérieur", "2023-05", "2024-01", 2)]
    [InlineData("vice-ministre de la région, de la mer et de l'intérieur", "2022-05", "2024-01", 2)]
    public void AFunctionWithoutItsOrganizationJoinsTheSameOneWhenDatesAgree(string title, string starts, string ends, int expected) =>
        Assert.Equal(expected, Episodes.Build([Office("Ministre", "2022-05-21", "2024-01-09"), Place(title, null, [], [], starts, ends)]).Length);

    // « Ministère de l'intérieur », déduit de « ministre de l'intérieur », ne sépare pas l'acte de la fonction datée.
    [Fact]
    public void ADeducedOrganizationDoesNotSplitAnOffice()
    {
        Placed[] acts = [Act("ministre d'Etat, ministre de l'intérieur", "ACTE1", "2022-05-20"), Act("ministre d'Etat, ministre de l'intérieur", "ACTE2", "2022-07-04")];
        Placed Deduced(Placed act, Guid org) => act with { Org = org, OrgLabel = "Ministère de l'intérieur", Deduced = true };
        var offices = new[] { Office("Ministre", "2022-05-21", "2022-07-04"), Office("Ministre", "2022-07-05", "2024-01-09") };
        foreach (var org in new[] { Archives, Guid.NewGuid() })
        {
            var episodes = Episodes.Build([.. offices, .. acts.Select(a => Deduced(a, org))]);
            Assert.Equal([2, 2], episodes.Select(e => e.Proofs.Length));
            Assert.All(episodes, e => Assert.Equal((Archives, "Ministre"), (e.Org!.Value, e.Title)));
        }
        // Deux prises de fonctions à huit jours d'écart : chaque acte rejoint la plus proche.
        Placed[] close = [Office("Ministre", "2025-10-05", "2025-10-10"), Office("Ministre", "2025-10-13", "2026-02-26"),
            Deduced(Act("ministre de l'intérieur", "ACTE3", "2025-10-05"), Archives), Deduced(Act("ministre de l'intérieur", "ACTE4", "2025-10-12"), Archives)];
        Assert.Equal([("2025-10-05", "ACTE3"), ("2025-10-13", "ACTE4")], Episodes.Build(close).Select(e => (e.Start!.Raw!, e.Proofs[1].Fact.Key)).Order());
        // Sans autre pièce, l'organisme déduit reste.
        Assert.Equal(Archives, Assert.Single(Episodes.Build([Deduced(acts[0], Archives)])).Org);
    }

    // L'annonce d'une nomination ne nomme pas l'organisme à part. Le décret qui suit n'a souvent pas de date d'effet.
    [Theory]
    [InlineData("directeur des archives", "2024-04-02", 1)]
    [InlineData("directeur des archives", "2024-04-12", 2)]
    [InlineData("directeur des archives et du livre", "2024-04-02", 2)]
    public void AnAnnouncementJoinsTheDecreeSignedSoonAfter(string announced, string signed, int expected)
    {
        var decree = Act("directeur des archives", "ACTE1", signed) with { Org = Archives, OrgLabel = "Direction des archives" };
        foreach (var deduced in new[] { false, true })
            Assert.Equal(expected, Episodes.Build([Act(announced, "ANNONCE", "2024-03-05"), decree with { Deduced = deduced }]).Length);
    }

    // Couples réels qu'une règle plus large réunissait à tort.
    [Theory]
    [InlineData("lieutenant de réserve", "sous-lieutenant de réserve")]
    [InlineData("cheffe de cabinet", "cheffe adjointe de cabinet")]
    [InlineData("juge", "juge de l'application des peines")]
    public void TwoOfficesNamedTheSameMonthStayApart(string one, string other)
    {
        foreach (var org in new Guid?[] { null, Archives })
            Assert.Equal(2, Episodes.Build([Act(one, "ACTE1", "2024-03-05") with { Org = org }, Act(other, "ACTE2", "2024-03-07") with { Org = org }]).Length);
    }

    [Fact]
    public void AnAnnouncementNeverJoinsTheActThatEndsTheOffice() =>
        Assert.Equal(2, Episodes.Build([Act("directeur des archives", "ANNONCE", "2024-03-05"), Act("directeur des archives", "ACTE1", "2024-03-02", ending: true) with { Org = Archives, OrgLabel = "Direction des archives" }]).Length);

    // Un agenda ou une audition cite la fonction sans nommer l'organisme à part, et ne dit que sa date (#820).
    [Theory]
    [InlineData("ministre de l'intérieur 2018-01-10; ministre de l'intérieur 2018-03-02; ministre de l'intérieur 2019-06-01", "2018-01-10/2019-06-01")]
    // Un autre poste entre les deux : deux passages.
    [InlineData("ministre de l'intérieur 2018-01-10; ministre du budget 2019-02-01; ministre de l'intérieur 2020-06-01", "2018-01-10/2018-01-10 2019-02-01/2019-02-01 2020-06-01/2020-06-01")]
    // Le même poste écrit plus longuement, ou un poste d'un autre rang, ne les sépare pas.
    [InlineData("ministre de l'intérieur 2018-01-10; ministre de l'intérieur et des outre-mer 2018-02-01; ministre de l'intérieur 2018-03-02", "2018-01-10/2018-03-02 2018-02-01/2018-02-01")]
    [InlineData("ministre de l'intérieur 2018-01-10; maire de Ville 2018-02-01; ministre de l'intérieur 2018-03-02", "2018-01-10/2018-03-02 2018-02-01/2018-02-01")]
    public void MeetingsAttestOneOfficeUntilAnotherComesBetween(string meetings, string expected)
    {
        var facts = meetings.Split("; ").Select(m => Meeting(m[..^11], m[^10..])).ToArray();
        foreach (var order in new[] { facts, [.. facts.Reverse()] })
            Assert.Equal(expected.Split(' '), Episodes.Build(order).Select(e => $"{e.FirstSeen:yyyy-MM-dd}/{e.LastSeen:yyyy-MM-dd}").Order());
    }

    // Une fin écrite sépare aussi : le rendez-vous d'après prouve un second passage.
    [Theory]
    [InlineData("2018-06-01", 1)]
    [InlineData("2021-06-01", 2)]
    [InlineData("2016-06-01", 2)]
    public void AMeetingOutsideTheWrittenDatesIsAnotherPeriod(string day, int expected)
    {
        var known = Act("ministre de l'intérieur", "ACTE1", "2017-05-17", starts: "2017-05-17", ends: "2020-07-06") with { Org = Ids.From("ministère", "ministre de l'intérieur"), Deduced = true };
        Assert.Equal(expected, Episodes.Build([known, Meeting("ministre de l'intérieur", day)]).Length);
    }

    private Placed Meeting(string title, string day)
    {
        var placed = Act(title, $"RDV{count}", day);
        return placed with { Org = Ids.From("ministère", title), Deduced = true, Fact = placed.Fact with { Attributes = new Dictionary<string, string> { ["signé_le"] = day, ["mesure"] = "rendez-vous" } } };
    }

    private Placed Office(string title, string starts, string ends) => Place(title, "Ministère de l'intérieur", [], [], starts, ends);

    private Placed Directory(string title, string org, string cites) => Place(title, org, [cites], new Dictionary<string, string>());

    private Placed Act(string title, string act, string signed, string? starts = null, string? ends = null, bool ending = false)
    {
        var placed = Place(title, null, [act], new Dictionary<string, string> { ["signé_le"] = signed, ["mesure"] = ending ? "fin de fonctions" : "nomination" }, starts, ends);
        return placed with { Fact = placed.Fact with { Key = act } };
    }

    private Placed At(string title, string? starts, string? ends, string? declared = null) =>
        Place(title, "Direction des archives", [], declared is null ? [] : new() { ["déclaré_le"] = declared }, starts, ends);

    private Placed Place(string title, string? org, string[] acts, Dictionary<string, string> attributes, string? starts = null, string? ends = null)
    {
        var (start, end) = (Read(starts), Read(ends));
        return new(new(Guid.NewGuid(), "source", $"clé {count++}", "fonction", Someone, org is null ? null : Archives, null, null, title,
            starts, start?.On, start?.Precision, ends, end?.On, end?.Precision, attributes, new(2026, 12, 1), new(2026, 12, 1)), Someone, true, org is null ? null : Archives, org, null, acts, null);
    }

    private static (DateOnly On, string Precision)? Read(string? raw) => raw is null ? null
        : (DateOnly.ParseExact(raw + "-01-01"[..(10 - raw.Length)], "yyyy-MM-dd", CultureInfo.InvariantCulture), raw.Length switch { 4 => "year", 7 => "month", _ => "day" });
}
