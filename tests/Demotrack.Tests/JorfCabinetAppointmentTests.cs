using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfCabinetAppointmentTests
{
    private const string ArticleId = "JORFARTI000000000001";
    private const string TextId = "JORFTEXT000000000001";
    private const string ArticlePath = "20250102-000000/jorf/global/article/JORF/ARTI/00/00/00/00/00/" + ArticleId + ".xml";
    private const string VersionPath = "20250102-000000/jorf/global/texte/version/JORF/TEXT/00/00/00/00/00/" + TextId + ".xml";
    private const string Office = "ministre déléguée auprès du ministre du travail et de la ministre de la cohésion, chargée de la formation";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadsTheSameCabinetFunctionFromIndividualAndCollectiveAppointments(bool collective)
    {
        var article = Appointment();
        if (collective)
        {
            article = article with
            {
                Excerpt = "Mme Camille ROBIN, conseillère sociale ;",
                ContextExcerpt = $"Sont nommés au cabinet de la {Office}, à compter du 8 janvier 2025 :",
                ContextLocator = $"{ArticlePath} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 1 ({ArticleId})"
            };
        }

        Assert.Equal(new JorfCabinetAppointment("conseillère sociale", $"La {Office}",
            "ministre déléguée chargée de la formation", "Alix Blanc", 2, collective ? 1 : 0), article.Read());
    }

    [Fact]
    public void RejectsConflictingOrIncompleteAppointmentEvidence()
    {
        var article = Appointment();
        Assert.Null((article with { SignatureExcerpt = "Fait le 1er janvier 2025.\nPour la ministre et par délégation :\nAlix Blanc" }).Read());
        Assert.Null((article with { AuthorityLocator = article.AuthorityLocator.Replace("20250102", "20250103", StringComparison.Ordinal) }).Read());
        Assert.Null((article with { Title = article.Title.Replace("formation", "jeunesse", StringComparison.Ordinal) }).Read());
        Assert.Null((article with { EffectiveOn = article.EffectiveOn.AddDays(1) }).Read());
        Assert.Null((article with { SubjectName = "Camille Martin" }).Read());
    }

    [Fact]
    public void PreservesTheFullRemitOfTheSignatory()
    {
        const string office = "ministre déléguée auprès de la Première ministre, chargée de la formation, porte-parole du Gouvernement";
        var article = Appointment();
        article = article with
        {
            Title = article.Title.Replace(Office, office, StringComparison.Ordinal),
            Excerpt = article.Excerpt.Replace(Office, office, StringComparison.Ordinal),
            AuthorityExcerpt = $"La {office},"
        };
        Assert.Equal("ministre déléguée chargée de la formation, porte-parole du Gouvernement", article.Read()?.Portfolio);
    }

    internal static JorfCabinetArticle Appointment() => new(TextId, ArticleId,
        $"Arrêté du 1er janvier 2025 portant nomination au cabinet de la {Office}", "Camille Robin",
        new(2025, 1, 2), new(2025, 1, 1), new(2025, 1, 8),
        $"Mme Camille ROBIN est nommée conseillère sociale au cabinet de la {Office}, à compter du 8 janvier 2025.",
        $"{ArticlePath} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 2 ({ArticleId})", null, null,
        $"La {Office},", $"{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
        "Fait le 1er janvier 2025.\nAlix Blanc", $"{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})");
}
