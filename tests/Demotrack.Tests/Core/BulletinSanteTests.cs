using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class BulletinSanteTests
{
    private static readonly Edition Bulletin = new("bo-2019-06", "https://sante.gouv.fr/bo-2019-06.pdf", new(2026, 12, 30));
    private static readonly Row[] Rows = [.. new BulletinSante().Read(new MemoryStream(Extrait.Bytes("bulletin-sante.pdf")), Bulletin)];

    [Fact]
    public void ADelegationGivesThePostAndTheAgency()
    {
        var held = Rows.OfType<Claim>().Single(c => c.Title == "directeur de cabinet");
        Assert.Equal("Santé publique France", held.Org!.Label);
        Assert.Equal(("SSAX1930291S", "2019-06-11", "https://sante.gouv.fr/bo-2019-06.pdf#page=1"),
            (held.Attributes["texte"], held.Attributes["signé_le"], held.Attributes["page"]));
        Assert.Equal("directeur scientifique, adjoint au directeur général", Rows.OfType<Claim>().Single(c => c.Person!.GivenNames == "Jean-Claude").Title);
    }

    [Fact]
    public void ADecisionIsAskedAsAnArticleOfTheOfficialJournal()
    {
        var act = Assert.Single(Rows.OfType<ToRead>());
        Assert.Equal("bo-2019-06-p2-1", act.Key);
        // La césure disparaît, le mot collé à la date s'en sépare et les visas ne sont pas envoyés.
        Assert.StartsWith("Décision DG n° 304-2019 du 11 juin 2019 relative à la désignation du pharmacien responsable et du pharmacien responsable intérimaire de l’établissement pharmaceutique pour la protection", act.Title);
        Assert.Contains(act.Lines, l => l.Contains("est désignée, à compter du 10 juin 2019, pharmacien responsable de l’établissement", StringComparison.Ordinal));
        Assert.DoesNotContain(act.Lines, l => l.StartsWith("Vu ", StringComparison.Ordinal) || l.StartsWith("BO Santé", StringComparison.Ordinal));
        // Le signe « fi » est perdu dans ce fichier : sa largeur le rend.
        Assert.Contains(act.Lines, l => l.Contains("certificat", StringComparison.Ordinal) || l.Contains("falsifié", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Décision du 6 mars 2025 portant agrément pour la pratique des examens génétiques", 0)]
    [InlineData("Arrêté du 6 mars 2025 portant nomination au comité d'exemple", 1)]
    public void ALicenceIsNotAnOffice(string title, int expected) => Assert.Equal(expected, Acts(title, "NOR : SSAA2500001A", "M. Alix FICTIF est nommé membre.").Length);

    [Fact]
    public void ATitleQuotedInAListOpensNoActAndACircularClosesTheLast()
    {
        Assert.Empty(BulletinSante.Acts([new(1, "Arrêté du 6 mars 2025 portant nomination (JO du 8 mars)"), new(1, "Arrêté du 7 mars 2025 portant nomination")], Bulletin, "2025"));
        var act = Assert.Single(BulletinSante.Acts([new(1, "Arrêté du 6 mars 2025 portant nomination"), new(1, "La ministre de l'exemple,"), new(1, "Vu le code ;"),
            new(1, "M. Alix FICTIF est nommé."), new(2, "NOTE D'INFORMATION du 7 mars 2025"), new(2, "Mme Bo ESSAI")], Bulletin, "2025"));
        Assert.Equal(["M. Alix FICTIF est nommé."], act.Lines);
    }

    private static JorfArticle[] Acts(params string[] text) =>
        [.. BulletinSante.Acts([.. text.Select(t => new Paragraph(1, t))], Bulletin, "2025").Where(a => !BulletinSante.IsLicence(a.Title))];
}
