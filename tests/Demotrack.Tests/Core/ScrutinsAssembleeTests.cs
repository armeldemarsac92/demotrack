using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ScrutinsAssembleeTests
{
    private static readonly Row[] Rows = [.. new ScrutinsAssemblee().Read(Extrait.ZipFolder("scrutins"), new("17", "https://exemple.test", new(2026, 12, 24)))];
    private static Participation[] Votes(string ballot) => [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == ballot)];

    [Fact]
    public void ANamedCountMatchesThePublishedResult()
    {
        var ballot = Rows.OfType<Activity>().Single(a => a.Key == "VTANR5L17V10349");
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/17/scrutins/10349", ballot.Details["page"]);
        Assert.Equal("DLR5L16N46821", ballot.Details[DossiersLegislatifs.Key]);
        Assert.All(ScrutinsAssemblee.Positions, p => Assert.Equal(ballot.Details[p.Position], $"{Votes(ballot.Key).Count(v => v.Value!.Split(", ")[0] == p.Position)}"));
        Assert.Equal(4, Votes(ballot.Key).Count(v => v.Value!.EndsWith(", par délégation", StringComparison.Ordinal)));
    }

    // La source ne donne pas de nom : le votant n'est désigné que par son identifiant officiel.
    [Fact]
    public void AVoterIsKnownOnlyByTheOfficialIdentifier() => Assert.All(Rows.OfType<Participation>(), v =>
    {
        Assert.Equal(new Identifier("assemblee", v.Person!.Key), Assert.Single(v.Person.Identifiers));
        Assert.Equal("", v.Person.RawName);
    });

    [Fact]
    public void ANonVoterKeepsTheReasonOfTheSourceAndIsNeverAbsent()
    {
        Assert.Equal(["non-votant, préside l'Assemblée nationale", "non-votant, préside la séance"],
            Votes("VTANR5L17V10349").Select(v => v.Value!).Where(v => v.StartsWith("non-votant", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(Rows, r => Assert.DoesNotContain("absen", r.Excerpt.ToLowerInvariant()));
    }

    // Avant 2015, certains scrutins ne nomment que les députés en désaccord avec leur groupe.
    [Fact]
    public void ABallotThatNamesOnlyDissentersSaysSo()
    {
        var ballot = Rows.OfType<Activity>().Single(a => a.Key == "VTANR5L14V66");
        Assert.Equal(("DecompteDissidentsPositionGroupe", "90"), (ballot.Details["publication"], ballot.Details["pour"]));
        Assert.True(Votes(ballot.Key).Count(v => v.Value == "pour") is > 0 and < 90);
    }
}
