using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AppointmentEvidenceTests
{
    private const string Holder = "Élia d’Argelune";
    private const string TextId = "JORFTEXT000000000001";
    private const string ArticleId = "JORFARTI000000000002";

    [Theory]
    [InlineData("Présidente", "Section des études, des concours et des archives",
        "présidente de la section des études, des concours et des archives du Conseil d’État",
        "presidente de la section des etudes, des concours et des archives", "Conseil d’État")]
    [InlineData("Directeur du cabinet adjoint", "Cabinet du ministre des archives",
        "directeur du cabinet adjoint au cabinet du ministre des archives", "directeur du cabinet adjoint au cabinet du ministre des archives", null)]
    [InlineData("Directrice générale", "Direction générale des études (DGE)",
        "directrice générale des études à l’administration centrale du ministère des archives", "directrice generale des etudes", "Ministère des archives")]
    [InlineData("Cheffe de service", "Service des études", "cheffe du service des études (groupe II)", "cheffe du service des etudes", null)]
    [InlineData("Conseillère technique au cabinet du ministre des archives", "Cabinet du ministre des archives",
        "conseillère technique, au cabinet du ministre des archives", "conseillere technique au cabinet du ministre des archives", null)]
    [InlineData("Sous-directrice", "Sous-direction des études", "sous-directrice des études au sein du ministère des archives",
        "sous-directrice des etudes", "Ministère des archives")]
    [InlineData("Sous-directrice", "Sous-direction des études", "sous-directrice des études au sein du ministère des transports",
        "sous-directrice des etudes", "Ministère des transports")]
    [InlineData("Cheffe de service", "Service des études", "cheffe du service des études (groupe II), à la direction générale de l’instruction (DGI)",
        "cheffe du service des etudes", "Direction générale de l’instruction - DGI")]
    public void ReadsTheSameAssignmentFromTheDirectoryAndTheCitedAppointment(
        string role, string organization, string excerptRole, string key, string? institution)
    {
        Assert.Equal(key, JorfAppointmentEvidence.Assignment(role, organization));
        Assert.Equal(new JorfAppointmentClause(key, new DateOnly(2025, 1, 1),
            institution is null ? null : JorfAppointmentEvidence.Institution(institution)), JorfAppointmentEvidence.Measure(
            $"Mme Élia D'ARGELUNE, directrice des médiathèques, est nommée {excerptRole}, à compter du 1er janvier 2025.",
            Holder, "nomination"));
    }

    [Theory]
    [InlineData("  Direction générale de l’instruction\u00a0(DGI)  ", "direction generale de l'instruction")]
    [InlineData("  Ministère des archives ", "ministere des archives")]
    [InlineData("Ministère des transports", "ministere des transports")]
    [InlineData(" \u00a0", null)]
    public void NormalizesInstitutionNamesAndRemovesDirectoryAcronyms(string name, string? expected) =>
        Assert.Equal(expected, JorfAppointmentEvidence.Institution(name));

    [Theory]
    [InlineData("directrice générale des études.")]
    [InlineData("directrice générale des études, à compter du 31 février 2025.")]
    [InlineData("directrice générale des études, à compter du 1er janvier 2025, pour une durée de six mois.")]
    [InlineData("directrice générale des études, sous réserve de son acceptation, à compter du 1er janvier 2025.")]
    [InlineData("directrice générale des études et Mme Noa Castorive, à compter du 1er janvier 2025.")]
    [InlineData("directrice générale des études, auparavant au cabinet du ministre des archives, à compter du 1er janvier 2025.")]
    [InlineData("directrice générale des études au sein du ministère des archives, au sein du ministère des transports, à compter du 1er janvier 2025.")]
    [InlineData("directrice générale des études au sein du ministère des archives et du ministère des transports, à compter du 1er janvier 2025.")]
    [InlineData("directrice générale des études au sein du ministère des archives, avec une mission dans un autre ministère, à compter du 1er janvier 2025.")]
    public void RequiresAnExplicitUnconditionalAppointmentOfTheNamedHolder(string excerptRole)
    {
        Assert.Null(JorfAppointmentEvidence.Measure($"Mme {Holder} est nommée {excerptRole}", Holder, "nomination"));
    }

    [Fact]
    public void AnUndatedCessationRetainsItsAssignmentForAnExplicitCitation()
    {
        const string excerpt = "Il est mis fin, à sa demande, aux fonctions de Mme Élia D'ARGELUNE en qualité de directrice générale des études";
        var assignment = JorfAppointmentEvidence.Assignment("Directrice générale", "Direction générale des études");
        Assert.Equal(new JorfAppointmentClause(assignment!, null),
            JorfAppointmentEvidence.Measure(excerpt + ".", Holder, "fin_fonctions"));
        Assert.Null(JorfAppointmentEvidence.Measure(excerpt + ", à compter de février 2025.", Holder, "fin_fonctions"));
        Assert.Null(JorfAppointmentEvidence.Measure(excerpt + ".", "Elia d’Argelune", "fin_fonctions"));
        Assert.Equal("élia d'argelune", JorfAppointmentEvidence.Holder(" E\u0301lia\u00a0d’ARGELUNE "));
    }

    [Theory]
    [InlineData("https://www.legifrance.gouv.fr/jorf/id/" + TextId, TextId)]
    [InlineData("https://www.legifrance.gouv.fr/jorf/article_jo/" + ArticleId, ArticleId)]
    [InlineData("https://www.legifrance.gouv.fr/jorf/texte_jo/" + TextId + "#" + ArticleId, TextId + "#" + ArticleId)]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?dateTexte=&cidTexte=" + TextId + "#" + ArticleId, TextId + "#" + ArticleId)]
    [InlineData("https://www.legifrance.gouv.fr/affichTexte.do?cidTexte=" + TextId + "&cid%54exte=" + TextId, null)]
    [InlineData("https://www.legifrance.gouv.fr.example.org/jorf/id/" + TextId, null)]
    [InlineData("https://www.legifrance.gouv.fr/jorf/article_jo/" + ArticleId + "#JORFARTI000000000003", null)]
    public void ReadsOnlyOfficialReferencesAndKeepsTheArticleScope(string url, string? expected)
    {
        Assert.Equal(expected, OfficialActReference.Read(url));
    }
}
