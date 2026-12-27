using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// L'extrait est réel : trois rencontres d'Engie, dont une écrite deux fois, et une sans organisme français.
public sealed class RencontresCommissionTests
{
    private const string Engie = "90947457424-20";
    private static readonly Row[] Rows = Read([Engie]);

    [Fact]
    public void AMinisterOfTheCommissionMeetsAFrenchRegistrant()
    {
        var meeting = Rows.OfType<Activity>().Single(a => a.Starts!.Raw == "2025-01-22");
        Assert.Equal(("State of play of Energy sector", RencontresCommission.Kind), (meeting.Title, meeting.Kind));
        var parties = Rows.OfType<Participation>().Where(p => p.Activity == meeting).ToArray();
        Assert.Equal(["ENGIE"], parties.Where(p => p.Role == RencontresCommission.Received).Select(p => p.Org!.Label));
        Assert.Equal(["Ioan-Dragos Tudorache", "Stéphane Séjourné"], parties.Where(p => p.Role == RencontresCommission.Host).Select(p => p.Person!.RawName).Order(StringComparer.Ordinal));
        Assert.Equal(("Stéphane", "Séjourné"), parties.Select(p => p.Person).OfType<PersonMention>().Where(p => p.FamilyName == "Séjourné").Select(p => (p.GivenNames, p.FamilyName)).Single());
    }

    // La même rencontre est écrite une fois par directeur présent.
    [Fact]
    public void AMeetingWrittenTwiceIsOneMeetingWithBothHosts()
    {
        var meeting = Rows.OfType<Activity>().Single(a => a.Starts!.Raw == "2026-11-19");
        Assert.True(Rows.OfType<Participation>().Count(p => p.Activity == meeting && p.Role == RencontresCommission.Host) > 1);
        // Les organismes étrangers reçus en même temps restent un texte : ils n'ont pas de fiche.
        Assert.Contains("Hydrogen Europe", meeting.Details[RencontresCommission.Others]);
        Assert.All(Rows.OfType<OrgMention>(), o => Assert.Equal(Engie, o.Identifiers[0].Value));
    }

    [Fact]
    public void AMeetingWithoutAFrenchRegistrantIsLeftOut()
    {
        Assert.Equal(3, Rows.OfType<Activity>().Count());
        Assert.Empty(Read([]));
        Assert.Equal(new DateOnly(2026, 12, 26), new RencontresCommission().PublishedOn(Content()));
    }

    private static MemoryStream Content() => new(Extrait.Bytes("rencontres-commission.xml"));
    private static Row[] Read(HashSet<string> kept) => [.. new RencontresCommission().Read(Content(), new("e", "https://exemple.test", new(2026, 12, 26)) { Kept = kept })];
}
