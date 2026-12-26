using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfCitedTests
{
    // Des phrases réelles du Journal officiel, aux noms changés.
    [Theory]
    [InlineData("3° Mme Anne-Laure ESSAI, attachée principale d'administration de l'Etat, cheffe du bureau politiques et performance achat et à Mme Marie FICTIVE, attachée, son adjointe ;",
        "Mme", "ESSAI", "attachée principale d'administration de l'Etat, cheffe du bureau politiques et performance achat")]
    [InlineData("Délégation est donnée à M. Paul Fictif, administrateur de l'Etat, à Mme Anne-Laure Éssai, administratrice hors classe, cheffe du bureau Afrique, à l'effet de signer, au nom du ministre, tous actes.",
        "Mme", "Éssai", "administratrice hors classe, cheffe du bureau Afrique")]
    [InlineData("En cas d'absence de Mme Anne-Laure Essai, délégation est donnée à M. Paul Fictif.", "Mme", "Essai", null)]
    [InlineData("M. le colonel Anne-Laure Essai reçoit délégation.", "M.", "Essai", null)]
    [InlineData("Mme Anne-Laure Essailant, cheffe de bureau.", null, null, null)]
    [InlineData("Mme Anne-Laure Autre, cheffe du bureau Essai.", null, null, null)]
    public void ACitedPersonIsFoundWithTheirQuality(string line, string? civility, string? family, string? quality)
    {
        var article = new JorfArticle("JORFARTI1", "JORFTEXT1", "Décision du 13 novembre 2026 portant délégation de signature", "ABCD2600000S", "2026-11-13", "2026-11-15", [line]);
        var rows = JorfCited.Read(article, article.Lines, [new("Anne-Laure", "Essai")]).ToArray();
        if (family is null)
        {
            Assert.Empty(rows);
            return;
        }
        var person = Assert.IsType<PersonMention>(rows[0]);
        Assert.Equal((civility, "Anne-Laure", family, "JORFTEXT1"), (person.Civility, person.GivenNames, person.FamilyName, person.Attributes["texte"]));
        var claim = Assert.IsType<Claim>(rows[1]);
        Assert.Equal((quality, quality is null ? "délégation de signature" : "fonction"), (claim.Title, claim.Kind));
        Assert.Null(claim.Starts);
    }
}
