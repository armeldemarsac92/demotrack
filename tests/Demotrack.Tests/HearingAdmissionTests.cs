using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HearingAdmissionTests
{
    private const string Line = "Élie Exemple, secrétaire de Société A et Alex Témoin, président de Société B.";
    private static readonly RawCitation[] Proof = [new(1, Line)];
    private static readonly NormalizedFact First = new(1, "autre", "affirme", "Élie Exemple", "secrétaire", "Société A");
    private static readonly NormalizedFact Second = new(1, "exercice", "affirme", "Alex Témoin", "président", "Société B");
    private static readonly PositionReview Left = new("secrétaire", "Société A", null, null, true, true, Proof,
        N: 1, Titulaire: "Élie Exemple", Nature: "exercice", Prenom: "Élie", Nom: "Exemple", PassageTitulaire: 1);
    private static readonly PositionReview Right = new("président", "Société B", null, null, true, true, Proof,
        N: 2, Titulaire: "Alex Témoin", Nature: "exercice", Prenom: "Alex", Nom: "Témoin", PassageTitulaire: 1);

    [Fact]
    public void ListPreservesEachAttributionRegardlessOfReviewOrder()
    {
        var publications = Admit([First, Second], Right, Left);
        Assert.Equal(["Élie", "Alex"], publications.Select(p => p.GivenName));
        Assert.Equal(Admit([First, Second], Left, Right).Select(p => p.Facts.Single().Index),
            publications.Select(p => p.Facts.Single().Index));
        Assert.All(publications, p =>
        {
            Assert.Null(p.ReviewedSplit);
            Assert.Equal("https://example.test/annexe#p1", p.SubjectReference);
        });
        Assert.Empty(Admit([First, Second], Left));
        Assert.Empty(Admit([First, Second], Left, Left));
    }

    [Fact]
    public void ACompetingRoleForOneHolderDoesNotDisqualifyTheOther()
    {
        var third = Second with { Titulaire = First.Titulaire };
        var competing = Right with { N = 3, Titulaire = Left.Titulaire, Prenom = Left.Prenom, Nom = Left.Nom };
        var only = Assert.Single(Admit([First, Second, third], Left, Right, competing));
        Assert.Equal("Alex", only.GivenName);
        Assert.Empty(Admit([First, third with { Titulaire = "Elie Exemple" }], Left, competing with { N = 2 }));
    }

    [Fact]
    public void OverlappingHolderNamesCannotBypassTheReviewedSplit()
    {
        const string line = "Marie Louise Exemple, secrétaire de Société A et présidente de Société B.";
        RawCitation[] proof = [new(1, line)];
        var first = First with { Titulaire = "Marie Louise Exemple" };
        var second = Second with { Titulaire = "Louise Exemple", Fonction = "présidente" };
        var left = Left with { Titulaire = first.Titulaire, Prenom = "Marie Louise", Preuves = proof };
        var right = Right with { Titulaire = second.Titulaire, Prenom = "Louise", Nom = "Exemple", Fonction = "présidente", Preuves = proof };
        Assert.Empty(HearingAdmission.Publications(Guid.NewGuid(), "facts", Guid.NewGuid(), [first, second],
            [new(line, proof)], [left, right], new("annexe", "https://example.test/annexe", "couverture", ["p1"], null),
            [line], new DateOnly(2026, 12, 1), HearingRelease.Affiliation));
    }

    [Fact]
    public void BothReadingsMustIndependentlySupportTheAffiliation()
    {
        Assert.Empty(Admit([First], Left with { Seule = false }));
        Assert.Empty(Admit([First], Left with { Organisme = Second.Organisme }));
        Assert.Empty(Admit([First with { Nature = "nomination" }], Left));
        Assert.Empty(Admit([First with { Modalite = "hypothese" }], Left));
        Assert.Empty(Admit([First], Left with { Scission = [1, 2] }));
    }

    private static DocumentPublication[] Admit(NormalizedFact[] facts, params PositionReview[] reviews) =>
        HearingAdmission.Publications(Guid.NewGuid(), "facts", Guid.NewGuid(), facts, [new(Line, Proof)], reviews,
            new("annexe", "https://example.test/annexe", "couverture", ["p1"], null), [Line],
            new DateOnly(2026, 12, 1), HearingRelease.Affiliation);
}
