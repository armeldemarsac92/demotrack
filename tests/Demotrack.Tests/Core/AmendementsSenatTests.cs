using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AmendementsSenatTests
{
    private static readonly Row[] Rows = [.. new AmendementsSenat().Read(Extrait.Zip("ameli.sql"), new("ameli", "https://exemple.test", new(2026, 12, 25)))];
    private static Activity Amendment(string title) => Rows.OfType<Activity>().Single(a => a.Title == title);
    private static (string Matricule, string Role)[] Signers(string title) => [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == Amendment(title).Key).Select(p => (p.Person!.Key, p.Role))];

    // Quatre versions dans le fichier : seule la dernière compte.
    [Fact]
    public void OnlyTheLastVersionIsReadWithItsAuthorFirst()
    {
        var amendment = Amendment("Amendement n° II-2213 rectifié");
        Assert.Equal(("Non soutenu", "2025-12-11", "https://www.senat.fr/amendements/2025-2026/138/Amdt_II-2213.html"), (amendment.Status, amendment.Starts?.Raw, amendment.Details["page"]));
        Assert.Equal(("20022R", AmendementsAssemblee.Author), Signers(amendment.Title)[0]);
        Assert.Equal(5, Signers(amendment.Title).Count(s => s.Role == AmendementsAssemblee.Cosigner));
        Assert.Contains(Rows.OfType<Activity>(), a => a.Kind == AmendementsAssemblee.Bill && a.Key == amendment.Details[AmendementsAssemblee.BillKey]);
    }

    // Le parent est donné par l'identifiant d'une version : le numéro, lui, ne change pas.
    [Fact]
    public void ASubAmendmentKeepsTheNumberOfTheAmendmentItChanges()
    {
        Assert.Equal("senat-105433-COM-38", Amendment("Amendement n° COM-31 rectifié").Details[AmendementsAssemblee.ParentKey]);
        Assert.Contains(Rows.OfType<Activity>(), a => a.Key == "senat-105433-COM-38" && !a.Details.ContainsKey(AmendementsAssemblee.ParentKey));
    }

    [Fact]
    public void ASenatorSigningForACommitteeIsTheAuthor() => Assert.Equal(("04033B", AmendementsAssemblee.Author), Assert.Single(Signers("Amendement n° 194")));

    // Sans liste de signataires, le déposant est l'auteur.
    [Fact]
    public void ADepositorWithoutListIsTheAuthor() => Assert.Equal(("20018V", AmendementsAssemblee.Author), Assert.Single(Signers("Amendement n° II-45")));

    [Fact]
    public void AnAmendmentOfTheGovernmentIsNobodys() => Assert.Empty(Signers("Amendement n° 186"));

    // Sa première version nommait un auteur, que le Sénat a ensuite effacé.
    [Fact]
    public void AnAmendmentWithdrawnBeforeTheSittingIsNotAttributed()
    {
        Assert.Equal("Retiré avant la séance", Amendment("Amendement n° 52 rectifié").Status);
        Assert.DoesNotContain(Rows.OfType<Participation>(), p => p.Person!.Key == "19569H");
    }

    [Fact]
    public void AMotionIsNotAnAmendment() => Assert.Contains(Rows.OfType<Rejection>(), r => r.Reason == "motion de procédure");

    // Le fichier annonce du LATIN1.
    [Fact]
    public void AccentsAreRead() => Assert.Contains(Rows.OfType<Activity>(), a => a.Kind == AmendementsAssemblee.Bill && a.Title.Contains('é'));
}
