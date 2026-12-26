using System.Text;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ScrutinsSenatTests
{
    private static readonly Row[] Rows = [.. new ScrutinsSenat().Read(Extrait.Zip("dosleg.sql"), new("dosleg", "https://exemple.test", new(2026, 12, 24)))];
    private static Dictionary<string, int> Count(string ballot) => Rows.OfType<Participation>().Where(p => p.Activity.Key == ballot).CountBy(p => p.Value!.Split(", ")[0]).ToDictionary();

    [Fact]
    public void ANamedCountMatchesThePublishedResult()
    {
        var ballot = Rows.OfType<Activity>().Single(a => a.Key == "senat-2026-118");
        Assert.Equal((new DateOnly(2026, 11, 18), "https://www.senat.fr/scrutin-public/2026/scr2026-118.html"), (ballot.Starts!.Value, ballot.Details["page"]));
        Assert.Equal(("201", "124", "15"), (ballot.Details["pour"], ballot.Details["contre"], ballot.Details["abstention"]));
        var named = Count(ballot.Key);
        Assert.Equal((201, 124, 15), (named["pour"], named["contre"], named["abstention"]));
    }

    // « pour 2027 » est le titre de deux lois : l'intitulé complet les distingue.
    [Fact]
    public void ABallotIsTiedToTheOnlyLawItsTitleQuotes()
    {
        Assert.Equal("plfss2027", Rows.OfType<Activity>().Single(a => a.Key == "senat-2026-118").Details[DossiersLegislatifs.Key]);
        Assert.Equal("pjlf2025", Rows.OfType<Activity>().Single(a => a.Key == "senat-2024-93").Details[DossiersLegislatifs.Key]);
        // Deux lois du même intitulé : aucun lien.
        var text = Encoding.UTF8.GetString(Extrait.Bytes("dosleg.sql"));
        var twin = text.Split('\n').Single(l => l.Contains("\tpjlf2025", StringComparison.Ordinal));
        var rows = new ScrutinsSenat().Read(Extrait.ZipOf("dosleg.sql", text.Replace(twin, $"{twin}\n{twin.Replace("pjlf2025", "pjl24-999", StringComparison.Ordinal)}", StringComparison.Ordinal)), new("dosleg", "https://exemple.test", new(2026, 12, 24)));
        Assert.False(rows.OfType<Activity>().Single(a => a.Key == "senat-2024-93").Details.ContainsKey(DossiersLegislatifs.Key));
    }

    // Le Sénat annonce ici une voix pour de moins que la liste, et une contre de plus : les deux comptes sont gardés.
    [Fact]
    public void AGapBetweenTheResultAndTheNamesIsKept()
    {
        var details = Rows.OfType<Activity>().Single(a => a.Key == "senat-2024-93").Details;
        Assert.Equal(("114", "206"), (details["pour"], details["contre"]));
        Assert.Equal((115, 205), (Count("senat-2024-93")["pour"], Count("senat-2024-93")["contre"]));
    }

    [Fact]
    public void AVoterIsKnownByTheOfficialNumberAndTheVoteKeepsItsCircumstances()
    {
        var votes = Rows.OfType<Participation>().ToArray();
        Assert.All(votes, v => Assert.Equal(new Identifier("senat", v.Person!.Key), Assert.Single(v.Person.Identifiers)));
        Assert.Equal(28, votes.Count(v => v.Value!.EndsWith(", par délégation", StringComparison.Ordinal)));
        Assert.Single(votes, v => v.Value == "non-votant, déport");
        Assert.Contains(votes, v => v.Value == "non-votant, président de séance");
    }

    [Fact]
    public void EveryLocatorOpensItsLineInTheSourceFile()
    {
        var lines = Encoding.UTF8.GetString(Extrait.Bytes("dosleg.sql")).Split('\n');
        Assert.All(Rows.OfType<Participation>(), v => Assert.Contains(v.Person!.Key, lines[int.Parse(v.Locator.Split("#L")[1]) - 1].Split('\t')));
    }
}
