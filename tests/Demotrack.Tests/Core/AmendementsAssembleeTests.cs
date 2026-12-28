using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AmendementsAssembleeTests
{
    private static readonly Row[] Rows = [.. new AmendementsAssemblee().Read(Extrait.ZipFolder("amendements"), new("17", "https://exemple.test", new(2026, 12, 25)))];
    private static Activity Amendment(string title) => Rows.OfType<Activity>().Single(a => a.Title == title);
    private static Participation[] Signers(Activity amendment) => [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == amendment.Key)];

    [Fact]
    public void AnAmendmentNamesItsAuthorItsCosignersAndItsBill()
    {
        var amendment = Amendment("Amendement n° CE198");
        Assert.Equal(("Adopté", "https://www.assemblee-nationale.fr/dyn/17/amendements/0772/CION-ECO/CE198", "APRÈS ART. 22"), (amendment.Status, amendment.Details["page"], amendment.Details["article"]));
        Assert.Equal("PA2940", Assert.Single(Signers(amendment), s => s.Role == AmendementsAssemblee.Author).Person!.Key);
        Assert.Equal(35, Signers(amendment).Count(s => s.Role == AmendementsAssemblee.Cosigner));
        var bill = Assert.Single(Rows.OfType<Activity>(), a => a.Kind == AmendementsAssemblee.Bill && a.Key == amendment.Details[AmendementsAssemblee.BillKey]);
        Assert.StartsWith("https://www.assemblee-nationale.fr/dyn/17/dossiers/DLR5L17N", bill.Details["page"], StringComparison.Ordinal);
    }

    [Fact]
    public void AnAmendmentOfTheGovernmentIsNobodys() => Assert.Empty(Signers(Amendment("Amendement n° 96")));

    [Fact]
    public void ASubAmendmentKeepsTheAmendmentItChangesAndTheDayOfTheDecision()
    {
        var amendment = Amendment("Amendement n° 96");
        Assert.Equal(("AMANR5L17PO838901BTC1357P0D1N000046", "2025-05-07"), (amendment.Details[AmendementsAssemblee.ParentKey], amendment.Details[AmendementsAssemblee.Decided]));
        Assert.DoesNotContain(AmendementsAssemblee.ParentKey, Amendment("Amendement n° CE198").Details.Keys);
    }

    // « 6 (Rect) » se trouve à l'adresse « 6 ».
    [Fact]
    public void ACorrectedAmendmentKeepsItsAddress() => Assert.EndsWith("/2621/AN/6", Amendment("Amendement n° 6 (Rect)").Details["page"], StringComparison.Ordinal);

    // Adresses ouvertes sur le site de l'Assemblée le 28 décembre 2026.
    [Theory]
    [InlineData("PRJLANR5L17B3210", "I-CF1613", "CION_FIN", "amendements/3210A/CION_FIN/CF1613")]
    [InlineData("PRJLANR5L17B3210", "II-701 (Rect)", "AN", "amendements/3210C/AN/701")]
    [InlineData("PRJLANR5L17B3211", "AS1584", "CION-SOC", "amendements/3211/CION-SOC/AS1584")]
    public void ABudgetHasOneTextForEachPart(string bill, string number, string scope, string address) => Assert.Equal(address, AmendementsAssemblee.Address(bill, scope, number));

    // La source ne donne pas de nom : un signataire n'est désigné que par son identifiant officiel.
    [Fact]
    public void ASignerIsKnownOnlyByTheOfficialIdentifier() => Assert.All(Rows.OfType<Participation>(), s =>
        Assert.Equal((new Identifier("assemblee", s.Person!.Key), ""), (Assert.Single(s.Person.Identifiers), s.Person.RawName)));

    // Un avis porte le même numéro que le texte : il n'est pas amendé.
    [Fact]
    public void AnOpinionIsNotABill() => Assert.Equal(3, Rows.OfType<Activity>().Count(a => a.Kind == AmendementsAssemblee.Bill));
}
