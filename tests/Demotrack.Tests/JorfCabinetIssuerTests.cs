using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfCabinetIssuerTests
{
    private const string Archive = "JORF_20250109-000000.tar.gz";
    private const string Prefix = "20250109-000000/jorf/global/";
    private const string TextId = "JORFTEXT000000000001";
    private const string ArticleId = "JORFARTI000000000001";
    private const string VersionPath = "texte/version/JORF/TEXT/" + TextId + ".xml";
    private const string Office = "ministre déléguée auprès de la ministre de l’aménagement, du logement et de la nature, chargée des littoraux";
    private const string Authority = "La " + Office + ",";
    private const string Heading = "Sont nommés au cabinet de la " + Office + " :";
    private const string VersionTitle = "Arrêté du 1er janvier 2025 portant nomination au cabinet de la " + Office;
    private const string Nominee = "Mme Camille ROBIN, conseillère aménagement, logement et environnement, à compter du 8 janvier 2025 ;";
    private const string IndividualOffice = "ministre déléguée auprès du ministre de l’aménagement, chargée du littoral";
    private const string IndividualTitle = "Arrêté du 1er janvier 2025 portant nomination au cabinet de la " + IndividualOffice;
    private const string IndividualJob = "conseillère aménagement, logement et environnement";
    private const string IndividualStart = "Mme Camille ROBIN est nommée " + IndividualJob;
    private const string IndividualAssignment = " au cabinet de la " + IndividualOffice;
    private const string IndividualEffectiveDate = ", à compter du 8 janvier 2025.";
    private const string IndividualNominee = IndividualStart + IndividualAssignment + IndividualEffectiveDate;
    private const string JointlySupervisedOffice = "ministre déléguée auprès du ministre du travail, du plein emploi et de l'insertion " +
        "et du ministre de l'éducation nationale et de la jeunesse, chargée de l'enseignement et de la formation professionnels";
    private const string ListedCabinetOffice = "ministre déléguée auprès de la ministre de l’aménagement, chargée des espaces naturels, du littoral maritime";
    private const string CabinetOfficeWithComma = ListedCabinetOffice + ", et de la mer";
    private const string CabinetOfficeWithoutComma = ListedCabinetOffice + " et de la mer";
    private const string OfficeWithCompoundDomain = "ministre déléguée auprès de la ministre de l’aménagement, chargée du littoral, du contrôle des ponts";
    private const string PrimeMinisterTitle = "Arrêté du 1er janvier 2025 relatif à la composition du cabinet du Premier ministre";
    private const string PrimeMinisterHeading = "Sont nommés au cabinet du Premier ministre :";
    private const string PrimeMinisterAuthority = "Le Premier ministre,";
    private const string PrimeMinisterNominee = "Conseiller culture (chef de pôle) : M. Anaël MARTIN, à compter du 3 janvier 2025 ;";
    private static readonly InstitutionalNomination IndividualAppointment = new("Camille ROBIN", IndividualJob, "2025-01-08", 1);

    [Fact]
    public void RepeatedInstitutionalEvidenceKeepsTheWithdrawableDecisionAndItsIssuer()
    {
        var issuer = new JorfCabinetIssuer(Authority, "visas", "Fait le 1er janvier 2025.\nAlix Blanc", "signature");
        var article = new JorfMeasureArticle(TextId, ArticleId, "article.xml", VersionTitle,
            JorfConnector.InstitutionalMeasureKind, [Heading, Nominee, Nominee], new(issuer, "La " + Office));
        var after = Assert.Single(JorfConnector.ReadMeasureResponse(article, $$"""
            {"facts":[
                {"article":"{{ArticleId}}","kind":"nomination","name":"Camille ROBIN","role":"conseillère",
                 "effective_at":"2025-01-08","segment":3,"scope_segment":1,"scope_end_segment":null},
                {"article":"{{ArticleId}}","kind":"nomination","name":"Mme Camille ROBIN","role":"conseillère",
                 "effective_at":"8 janvier 2025","segment":2,"scope_segment":1,"scope_end_segment":null}
            ]}
            """));

        Assert.Equal("jorf:fact:27af330557341478aabe664b91f732cfeb5370d7bf840ad5a6e1c4e212076f0c", after.Id);
        Assert.Equal($"article.xml :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 2 ({ArticleId})", after.Locator);
        Assert.Equal("Camille ROBIN", after.PersonName);
        Assert.Equal("2025-01-08", after.EffectiveAt);
        Assert.Equal(issuer, after.CabinetIssuer);
    }

    [Theory]
    [InlineData("Fait le 1er janvier 2025.", Heading, VersionTitle, true)]
    [InlineData("Fait le 1er janvier 2025.", Heading, null, true)]
    [InlineData("Fait le 2 janvier 2025.", Heading, VersionTitle, false)]
    [InlineData("Fait le 1er janvier 2025.", "Sont nommés au cabinet de la ministre déléguée auprès de la ministre de l’aménagement, chargée de la forêt :", VersionTitle, false)]
    public async Task MapsPublisherProofForMatchedOfficeAndDate(string dateLine, string heading, string? articleTitle, bool hasIssuer)
    {
        var snapshot = await ReadDailyArchive(dateLine, heading, articleTitle: articleTitle);
        var decisions = snapshot.Observations.OfType<NominalDecisionObservation>();
        var decision = Assert.Single(decisions, decision => decision.Excerpt == Nominee);
        var undated = Assert.Single(decisions, decision => decision.Excerpt.StartsWith("M. Noé", StringComparison.Ordinal));
        Assert.Equal("conseillère aménagement, logement et environnement", decision.ExtractedRoleTitle);
        Assert.Equal("chef de cabinet", undated.ExtractedRoleTitle);
        Assert.Equal(VersionTitle, decision.Title);
        Assert.Equal([$"https://www.legifrance.gouv.fr/jorf/id/{TextId}",
            $"https://www.legifrance.gouv.fr/jorf/article_jo/{ArticleId}"], decision.Evidence.References);
        Assert.Null(undated.CabinetIssuer);
        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Equal(heading, decision.ContextExcerpt);

        if (hasIssuer)
        {
            const string signature = "Fait le 1er janvier 2025.\nAlix Blanc";
            Assert.Equal(new JorfCabinetSignatory("Alix Blanc", "La " + Office, "ministre déléguée chargée des littoraux",
                new DateOnly(2025, 1, 1)), JorfConnector.ReadCabinetSignatory(Authority, signature));
            Assert.Equal(new JorfCabinetAppointment("Camille ROBIN", "conseillère aménagement, logement et environnement",
                "La " + Office, new DateOnly(2025, 1, 8)), JorfConnector.ReadCollectiveCabinetAppointment(heading, Nominee));
            Assert.Equal(new JorfCabinetIssuer(Authority,
                $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
                signature,
                $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
        }
        else
        {
            Assert.Null(decision.CabinetIssuer);
        }
    }

    [Theory]
    [InlineData(CabinetOfficeWithComma, CabinetOfficeWithoutComma, CabinetOfficeWithoutComma, true)]
    [InlineData(CabinetOfficeWithoutComma, CabinetOfficeWithComma, CabinetOfficeWithoutComma, true)]
    [InlineData(CabinetOfficeWithComma, ListedCabinetOffice + " et des fleuves", CabinetOfficeWithoutComma, false)]
    [InlineData(CabinetOfficeWithComma + " et des fleuves", CabinetOfficeWithoutComma + " et des fleuves",
        CabinetOfficeWithoutComma + " et des fleuves", false)]
    [InlineData(OfficeWithCompoundDomain + ", et des canaux", OfficeWithCompoundDomain + " et des canaux",
        OfficeWithCompoundDomain + " et des canaux", false)]
    public async Task MapsTheSignedDelegatedPortfolioWithAnOptionalSerialComma(
        string titleOffice, string headingOffice, string signatoryOffice, bool hasIssuer)
    {
        var title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet de la {titleOffice}";
        var heading = $"Sont nommés au cabinet de la {headingOffice} :";
        var authority = $"La {signatoryOffice},";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading, title, title, authority: authority);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>(), decision => decision.Excerpt == Nominee);

        Assert.Equal(heading, decision.ContextExcerpt);
        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Equal(hasIssuer ? authority : null, decision.CabinetIssuer?.AuthorityExcerpt);
    }

    [Theory]
    [InlineData("ministre de l’enseignement supérieur et de la recherche", "ministre de l’enseignement supérieur et de la recherche")]
    [InlineData("ministre d’État, ministre de la cohésion et de la mer", "ministre de la cohésion et de la mer")]
    public async Task MapsPublisherProofForADirectMinister(string office, string portfolio)
    {
        var title = "Arrêté du 1er janvier 2025 portant nomination au cabinet du " + office;
        var authority = "Le " + office + ",";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", $"Sont nommés au cabinet du {office} :",
            title, title, authority: authority);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>(), decision => decision.Excerpt == Nominee);

        Assert.Equal(portfolio, JorfConnector.ReadCabinetSignatory(authority, "Fait le 1er janvier 2025.\nAlix Blanc")?.Portfolio);
        Assert.Equal(new JorfCabinetIssuer(authority,
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
            "Fait le 1er janvier 2025.\nAlix Blanc",
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
    }

    [Fact]
    public void RejectsAMinisterOfStateSigningWithASecondAuthority()
    {
        Assert.Null(JorfConnector.ReadCabinetSignatory(
            "Le ministre d’État, ministre de l’intérieur et le préfet de police,",
            "Fait le 1er janvier 2025.\nAlix Blanc"));
    }

    [Theory]
    [InlineData("du", "Le", "ministre délégué auprès de la Première ministre, chargé des relations avec le Parlement")]
    [InlineData("de la", "La", "ministre déléguée auprès du Premier ministre, chargée des relations avec le Parlement")]
    public async Task MapsTheSignatureOfAMinisterDelegatedToThePrimeMinister(string article, string signatoryArticle, string office)
    {
        var title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet {article} {office}";
        var heading = $"Sont nommés au cabinet {article} {office} :";
        var authority = $"{signatoryArticle} {office},";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading, title, title, authority: authority);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>(), decision => decision.Excerpt == Nominee);

        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Equal(heading, decision.ContextExcerpt);
        Assert.Equal(new JorfCabinetIssuer(authority,
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
            "Fait le 1er janvier 2025.\nAlix Blanc",
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
    }

    [Theory]
    [InlineData("M. Anaël MARTIN, directeur du cabinet ;", "2025-01-08", true)]
    [InlineData("M. Anaël MARTIN, directeur du cabinet, à compter du 9 janvier 2025 ;", "2025-01-09", false)]
    [InlineData("M. Anaël MARTIN, directeur du cabinet, à compter du 31 février 2025 ;", null, false)]
    public async Task MapsACollectiveHeadingDateOnlyWithinItsArticle(string member, string? effectiveAt, bool hasIssuer)
    {
        const string heading = "Sont nommés au cabinet de la " + Office + ", à compter du 8 janvier 2025 :";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, VersionTitle, VersionTitle,
            articleBody: $"{heading}<br/>{member}", otherArticleBody: "M. Hugo BERNARD, directeur adjoint du cabinet.",
            nominations: [new("Anaël MARTIN", "directeur du cabinet", effectiveAt, 2, 1)]);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());

        Assert.Equal(heading, decision.ContextExcerpt);
        Assert.Equal(member, decision.Excerpt);
        Assert.Equal(hasIssuer, JorfConnector.ReadCollectiveCabinetAppointment(heading, member) is not null);
        Assert.Equal(hasIssuer, decision.CabinetIssuer is not null);
        Assert.Equal(effectiveAt, decision.EffectiveOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Assert.EndsWith($", segment 1 ({ArticleId})", decision.ContextLocator);
        Assert.EndsWith($", segment 2 ({ArticleId})", decision.Evidence.Locator);
    }

    [Theory]
    [InlineData(PrimeMinisterTitle, null)]
    [InlineData(null, null)]
    [InlineData(PrimeMinisterTitle, "LEGITEXT000000000001")]
    public async Task MapsPrimeMinisterCabinetResponsesWithTheirArticleAndIssuerProof(string? articleTitle, string? additionalTitleId)
    {
        const string bareNameNominee = "Conseillère technique santé : Louise DUBOIS, à compter du 5 janvier 2025.";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, PrimeMinisterTitle, articleTitle,
            authority: PrimeMinisterAuthority, articleBody: $"{PrimeMinisterHeading}<br/>Au pôle culture :<br/>" +
                $"{PrimeMinisterNominee}<br/>Au pôle santé, prévention et solidarité :<br/>" +
                $"Conseiller santé : M. Hugo BERNARD ;<br/>{bareNameNominee}", additionalTitleId: additionalTitleId,
            routesPrimeMinisterCabinet: true, nominations:
            [
                new("Anaël MARTIN", "Conseiller culture (chef de pôle)", "2025-01-03", 3, 1),
                new("Louise DUBOIS", "Conseillère technique santé", "2025-01-05", 6, 1)
            ]);

        var decisions = snapshot.Observations.OfType<NominalDecisionObservation>().ToArray();
        Assert.Equal(2, decisions.Length);
        var culture = Assert.Single(decisions, decision => decision.Excerpt == PrimeMinisterNominee);
        var health = Assert.Single(decisions, decision => decision.Excerpt == bareNameNominee);
        Assert.Equal(new DateOnly(2025, 1, 3), culture.EffectiveOn);
        Assert.Equal(new DateOnly(2025, 1, 5), health.EffectiveOn);
        Assert.Equal(new JorfCabinetAppointment("Anaël MARTIN", "Conseiller culture (chef de pôle)", "Le Premier ministre",
            new DateOnly(2025, 1, 3)), JorfConnector.ReadCollectiveCabinetAppointment(PrimeMinisterHeading, culture.Excerpt));
        Assert.Equal(new JorfCabinetAppointment("Louise DUBOIS", "Conseillère technique santé", "Le Premier ministre",
            new DateOnly(2025, 1, 5)), JorfConnector.ReadCollectiveCabinetAppointment(PrimeMinisterHeading, health.Excerpt));
        Assert.All(decisions, decision =>
        {
            Assert.Equal(PrimeMinisterHeading, decision.ContextExcerpt);
            Assert.EndsWith($", segment 1 ({ArticleId})", decision.ContextLocator);
            Assert.Equal(new JorfCabinetIssuer(PrimeMinisterAuthority,
                $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
                "Fait le 1er janvier 2025.\nAlix Blanc",
                $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
        });
        Assert.EndsWith($", segment 3 ({ArticleId})", culture.Evidence.Locator);
        Assert.EndsWith($", segment 6 ({ArticleId})", health.Evidence.Locator);
    }

    [Theory]
    [InlineData(PrimeMinisterTitle, TextId)]
    [InlineData(null, "LEGITEXT000000000001")]
    [InlineData(VersionTitle, null)]
    public async Task DoesNotRouteAnArticleWithACompetingOrOnlyConsolidatedTitle(string? initialTitle, string? additionalTitleId)
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, PrimeMinisterTitle, initialTitle,
            authority: PrimeMinisterAuthority, articleBody: $"{PrimeMinisterHeading}<br/>{PrimeMinisterNominee}",
            additionalTitleId: additionalTitleId, routesPrimeMinisterCabinet: false);

        Assert.Empty(snapshot.Observations);
    }

    [Fact]
    public async Task DoesNotRouteACompositionArticleWithAMismatchedSignatureDate()
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, PrimeMinisterTitle, PrimeMinisterTitle,
            authority: PrimeMinisterAuthority, articleBody: $"{PrimeMinisterHeading}<br/>{PrimeMinisterNominee}",
            articleSignedAt: "2025-01-02", routesPrimeMinisterCabinet: false);

        Assert.Empty(snapshot.Observations);
    }

    [Theory]
    [InlineData(Heading)]
    [InlineData("Au pôle culture du cabinet du ministre de la cohésion :")]
    [InlineData("Pôle communication de la présidence de la République :")]
    public async Task WithholdsCabinetIssuerWhenTheResponseScopeCrossesACompetingHeading(string interruption)
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, PrimeMinisterTitle, PrimeMinisterTitle,
            authority: PrimeMinisterAuthority,
            articleBody: $"{PrimeMinisterHeading}<br/>{interruption}<br/>Au pôle culture :<br/>{PrimeMinisterNominee}",
            routesPrimeMinisterCabinet: true,
            nominations: [new("Anaël MARTIN", "Conseiller culture (chef de pôle)", "2025-01-03", 4, 1)]);

        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        Assert.Equal(PrimeMinisterNominee, decision.Excerpt);
        Assert.Equal(PrimeMinisterHeading, decision.ContextExcerpt);
        Assert.Equal(new DateOnly(2025, 1, 3), decision.EffectiveOn);
        Assert.Null(decision.CabinetIssuer);
    }

    [Fact]
    public async Task KeepsAnUndatedCabinetAppointmentWithOnlyItsOwnArticleEvidence()
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, PrimeMinisterTitle, PrimeMinisterTitle,
            authority: PrimeMinisterAuthority,
            articleBody: $"{PrimeMinisterHeading}<br/>Au pôle santé :<br/>Conseiller santé : M. Hugo BERNARD.",
            otherArticleBody: $"Au pôle culture :<br/>{PrimeMinisterNominee}<br/>" +
                "Sont nommés au cabinet du Premier ministre, à compter du 4 janvier 2025 :<br/>" +
                "Conseillère culture : Mme Louise DUBOIS.", routesPrimeMinisterCabinet: true,
            nominations: [new("Hugo BERNARD", "Conseiller santé", null, 3, 1)]);

        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        Assert.Equal("Conseiller santé : M. Hugo BERNARD.", decision.Excerpt);
        Assert.Equal(PrimeMinisterHeading, decision.ContextExcerpt);
        Assert.Null(decision.EffectiveOn);
        Assert.Null(decision.CabinetIssuer);
    }

    [Theory]
    [InlineData("Fait le 2 janvier 2025.", PrimeMinisterAuthority)]
    [InlineData("Fait le 1er janvier 2025.", "Le ministre de la culture,")]
    public async Task RequiresTheDirectDatedPrimeMinisterSignatureForIssuerProof(string signature, string authority)
    {
        var snapshot = await ReadDailyArchive(signature, heading: null, PrimeMinisterTitle, PrimeMinisterTitle,
            authority: authority, articleBody: $"{PrimeMinisterHeading}<br/>{PrimeMinisterNominee}",
            routesPrimeMinisterCabinet: true,
            nominations: [new("Anaël MARTIN", "Conseiller culture (chef de pôle)", "2025-01-03", 2, 1)]);

        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        Assert.Null(decision.CabinetIssuer);
    }

    [Theory]
    [InlineData(IndividualNominee)]
    [InlineData(IndividualStart + "," + IndividualAssignment + IndividualEffectiveDate)]
    public async Task MapsPublisherProofForAnIndividualCabinetAppointment(string excerpt)
    {
        const string authority = "La " + IndividualOffice + ",";
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, IndividualTitle, IndividualTitle,
            authority: authority, articleBody: excerpt, nominations: [IndividualAppointment]);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());

        Assert.Equal(new JorfCabinetAppointment("Camille ROBIN", IndividualJob, "La " + IndividualOffice,
            new DateOnly(2025, 1, 8)), JorfConnector.ReadIndividualCabinetAppointment(excerpt));
        Assert.Equal("Camille ROBIN", person.FamilyName);
        Assert.Equal("nomination", decision.DecisionKind);
        Assert.Equal(excerpt, decision.Excerpt);
        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Null(decision.ContextExcerpt);
        Assert.Null(decision.ContextLocator);
        Assert.Equal(new JorfCabinetIssuer(authority,
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
            "Fait le 1er janvier 2025.\nAlix Blanc",
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
    }

    [Theory]
    [InlineData("Fait le 1er janvier 2025.", JointlySupervisedOffice, true)]
    [InlineData("Fait le 2 janvier 2025.", JointlySupervisedOffice, false)]
    [InlineData("Fait le 1er janvier 2025.", "ministre déléguée auprès du ministre du travail, chargée de la formation", false)]
    public async Task MapsPublisherProofForASingleSignatoryUnderTwoSupervisingMinisters(
        string dateLine, string signatoryOffice, bool hasIssuer)
    {
        const string title = "Arrêté du 1er janvier 2025 portant nomination au cabinet de la " + JointlySupervisedOffice;
        const string excerpt = "Mme Camille ROBIN est nommée conseillère parlementaire et élue au cabinet de la "
            + JointlySupervisedOffice + IndividualEffectiveDate;
        var authority = $"La {signatoryOffice},";
        var snapshot = await ReadDailyArchive(dateLine, heading: null, title, title, authority: authority, articleBody: excerpt,
            nominations: [IndividualAppointment with { Role = "conseillère parlementaire et élue" }]);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());

        Assert.Equal(excerpt, decision.Excerpt);
        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Equal(hasIssuer ? new JorfCabinetIssuer(authority,
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
            $"{dateLine}\nAlix Blanc",
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})") : null,
            decision.CabinetIssuer);
    }

    [Theory]
    [InlineData("secrétaire d’État auprès du ministre de l’aménagement, chargée du littoral", false, false)]
    [InlineData("secrétaire d'Etat auprès du ministre du travail", true, false)]
    [InlineData("secrétaire d’État auprès du ministre du travail et de la ministre de la cohésion, chargée de la formation", true, false)]
    [InlineData("ministre auprès du ministre de l’aménagement, chargée du logement", true, false)]
    [InlineData("ministre des transports", false, true)]
    public async Task MapsTheSignedOfficeAtThePublisherTitleAndNomination(string office, bool collective, bool mixedAct)
    {
        var title = "Arrêté du 1er janvier 2025 portant " + (mixedAct ? "cessation de fonctions et " : "") +
            $"nomination au cabinet de la {office}";
        var body = collective
            ? $"Sont nommés au cabinet de la {office} :<br/>{Nominee}"
            : $"{IndividualStart} au cabinet de la {office}{IndividualEffectiveDate}";
        var authority = $"La {office},";
        const string signatureDate = "Fait le 1er janvier 2025.";
        var snapshot = await ReadDailyArchive(signatureDate, heading: null, title, title, authority: authority, articleBody: body,
            nominations: collective
                ? [new("Camille ROBIN", "conseillère aménagement, logement et environnement", "2025-01-08", 2, 1)]
                : [IndividualAppointment]);
        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        Assert.Equal("nomination", decision.DecisionKind);
        Assert.Equal(new DateOnly(2025, 1, 8), decision.EffectiveOn);
        Assert.Equal(new JorfCabinetIssuer(authority,
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
            $"{signatureDate}\nAlix Blanc",
            $"{Prefix}{VersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})"), decision.CabinetIssuer);
    }

    [Theory]
    [InlineData("La secrétaire d’État auprès du ministre des transports ou du ministre de l’éducation, chargée de la formation,")]
    [InlineData("La secrétaire d’État auprès du ministre des transports et de la préfète, chargée de la formation,")]
    [InlineData("La secrétaire d’État auprès du ministre des transports et le haut-commissaire de la République,")]
    [InlineData("La secrétaire d’État auprès du ministre des transports, chargé de la formation,")]
    [InlineData("La ministre auprès du ministre des transports, chargée de la formation et la secrétaire d’État à la jeunesse,")]
    public void RejectsAnAmbiguousAttachedCabinetAuthority(string authority)
    {
        Assert.Null(JorfConnector.ReadCabinetSignatory(authority, "Fait le 1er janvier 2025.\nAlix Blanc"));
    }

    [Theory]
    [InlineData("conseillère au cabinet de la ministre des transports")]
    [InlineData("cheffe de cabinet de la ministre des transports")]
    [InlineData("conseillère et directrice de cabinet")]
    public void RejectsAnIncompatibleCollectiveAppointmentUnderAnAttachedAuthority(string role)
    {
        const string heading = "Sont nommés au cabinet de la secrétaire d’État auprès du ministre de la cohésion, chargée de la formation :";
        Assert.Null(JorfConnector.ReadCollectiveCabinetAppointment(heading, $"Mme Camille ROBIN, {role}, à compter du 8 janvier 2025."));
    }

    [Theory]
    [InlineData("La ministre déléguée auprès du ministre du travail ou du ministre de l’éducation, chargée de la formation,")]
    [InlineData("La ministre déléguée auprès du ministre du travail et du préfet et du ministre de l’éducation, chargée de la formation,")]
    [InlineData("La " + JointlySupervisedOffice + " et la secrétaire d’État à la jeunesse,")]
    [InlineData("La " + JointlySupervisedOffice + ", et le haut-commissaire de la République,")]
    [InlineData("La " + JointlySupervisedOffice + " et le haut-commissaire de la République,")]
    [InlineData("La " + JointlySupervisedOffice + ", le haut-commissaire de la République,")]
    [InlineData("Le ministre du travail et la ministre de l’éducation,")]
    public void RejectsAlternativeAndAdditionalOfficesAsSingleDelegatedSignatories(string authority)
    {
        Assert.Null(JorfConnector.ReadCabinetSignatory(authority, "Fait le 1er janvier 2025.\nAlix Blanc"));
    }

    [Theory]
    [InlineData(IndividualNominee, "Arrêté du 2 janvier 2025 portant nomination au cabinet de la " + IndividualOffice, "Fait le 1er janvier 2025.")]
    [InlineData(IndividualNominee, IndividualTitle, "Fait le 1er janvier 2025.<br/>Pour la ministre et par délégation :")]
    [InlineData(IndividualStart + " au cabinet de la ministre déléguée auprès du ministre de l’aménagement, chargée du logement" + IndividualEffectiveDate,
        IndividualTitle, "Fait le 1er janvier 2025.")]
    public async Task KeepsAnIndividualNominationWhenThePublisherProofDoesNotMatch(
        string excerpt, string articleTitle, string signature)
    {
        var snapshot = await ReadDailyArchive(signature, heading: null, IndividualTitle, articleTitle,
            authority: "La " + IndividualOffice + ",", articleBody: excerpt, nominations: [IndividualAppointment]);

        var decision = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>());
        Assert.Equal(excerpt, decision.Excerpt);
        Assert.Null(decision.CabinetIssuer);
    }

    [Theory]
    [InlineData(IndividualStart + IndividualAssignment + ".")]
    [InlineData(IndividualStart + IndividualAssignment + ", à compter du 31 février 2025.")]
    [InlineData(IndividualStart + IndividualAssignment + ", à partir du 7 janvier 2025" + IndividualEffectiveDate)]
    [InlineData(IndividualStart + " en remplacement de Mme Noémie VERT" + IndividualAssignment + IndividualEffectiveDate)]
    [InlineData(IndividualStart + " et directrice" + IndividualAssignment + IndividualEffectiveDate)]
    [InlineData(IndividualStart + ", également directrice de la communication" + IndividualAssignment + IndividualEffectiveDate)]
    [InlineData(IndividualStart + ",," + IndividualAssignment + IndividualEffectiveDate)]
    [InlineData(IndividualStart + IndividualAssignment + ", pour une durée de six mois" + IndividualEffectiveDate)]
    public void RejectsAnIndividualClauseWithUncertainScope(string excerpt)
    {
        Assert.Null(JorfConnector.ReadIndividualCabinetAppointment(excerpt));
    }

    [Theory]
    [InlineData("Fait le 1er janvier 2025.\nPour la ministre et par délégation :\nAlix Blanc")]
    [InlineData("Fait le 1er janvier 2025.\nAlix Blanc\nJean Fleury")]
    [InlineData("Fait le 31 février 2025.\nAlix Blanc")]
    [InlineData("Fait le 1er janvier 2025.\nAlix Blanc et Jean Fleury")]
    public void RejectsAnInvalidSingleMinisterSignature(string signature)
    {
        Assert.Null(JorfConnector.ReadCabinetSignatory(Authority, signature));
    }

    [Theory]
    [InlineData("du ministre de l’aménagement", "chargé des littoraux")]
    [InlineData("du ministre de l’aménagement et de la ministre de la cohésion", "chargé des littoraux, de la mer et de la pêche")]
    public void PreservesTheMasculineMinisterialGradeInThePortfolio(string supervision, string portfolio)
    {
        var office = $"ministre délégué auprès {supervision}, {portfolio}";
        Assert.Equal(new JorfCabinetSignatory("Quentin Dupont", "Le " + office, "ministre délégué " + portfolio,
            new DateOnly(2025, 1, 1)),
            JorfConnector.ReadCabinetSignatory($"Le {office},", "Fait le 1er janvier 2025.\nQuentin Dupont"));
    }

    [Theory]
    [InlineData("Arrêté du 1er janvier 2025 portant nomination au cabinet du ministre délégué auprès du ministre de l’aménagement, chargé de la forêt", VersionTitle)]
    [InlineData("Arrêté du 2 janvier 2025 portant nomination au cabinet de la " + Office, VersionTitle)]
    [InlineData("Arrêté du 1er janvier 2025 portant cessation de fonctions au cabinet de la " + Office, VersionTitle)]
    [InlineData(VersionTitle, "Arrêté du 1er janvier 2025")]
    public async Task KeepsTheNominationWhenTheDocumentsDisagree(
        string versionTitle, string? articleTitle)
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", Heading, versionTitle, articleTitle);
        var nomination = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>(), decision => decision.Excerpt == Nominee);
        Assert.Null(nomination.CabinetIssuer);
    }

    [Fact]
    public async Task KeepsTheNominationWhenTheVisasContainAnotherAuthority()
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", Heading,
            extraAuthority: "Le ministre délégué auprès du ministre de l’aménagement, chargé de la forêt,");
        var nomination = Assert.Single(snapshot.Observations.OfType<NominalDecisionObservation>(), decision => decision.Excerpt == Nominee);
        Assert.Null(nomination.CabinetIssuer);
    }

    [Theory]
    [InlineData(VersionTitle)]
    [InlineData(null)]
    [InlineData("Version révisée")]
    public async Task KeepsTextReplacementFromAVersionOnlyDailyArchive(string? versionTitle)
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, versionTitle);
        Assert.Empty(snapshot.Observations);
        Assert.Empty(snapshot.ReplacedArticles!);
        Assert.Equal(new NominalTextScope(TextId, new DateOnly(2025, 1, 9)), Assert.Single(snapshot.ReplacedNominalTexts!));
    }

    [Fact]
    public async Task IgnoresInconsistentVersionIdentityForTextReplacement()
    {
        var snapshot = await ReadDailyArchive("Fait le 1er janvier 2025.", heading: null, versionCid: "JORFTEXT000000000002");
        Assert.Empty(snapshot.ReplacedNominalTexts!);
    }

    private static async Task<ObservationSnapshot> ReadDailyArchive(string dateLine, string? heading,
        string? versionTitle = VersionTitle, string? articleTitle = VersionTitle, string? extraAuthority = null,
        string versionCid = TextId, string authority = Authority, string? articleBody = null, string? otherArticleBody = null,
        string? additionalTitleId = null, InstitutionalNomination[]? nominations = null,
        bool? routesPrimeMinisterCabinet = null, string articleSignedAt = "2025-01-01")
    {
        const string structurePath = "texte/struct/JORF/TEXT/" + TextId + ".xml";
        const string otherArticleId = "JORFARTI000000000002";
        using var buffer = new MemoryStream();
        using (var compression = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(compression))
        {
            WriteXml(tar, VersionPath, $"""
                <TEXTE_VERSION>
                  <META>{Common(TextId, VersionPath)}<META_SPEC>
                    <META_TEXTE_CHRONICLE><CID>{versionCid}</CID><DATE_PUBLI>2025-01-09</DATE_PUBLI><DATE_TEXTE>2025-01-01</DATE_TEXTE></META_TEXTE_CHRONICLE>
                    <META_TEXTE_VERSION>{(versionTitle is null ? "" : $"<TITREFULL>{versionTitle}</TITREFULL>")}</META_TEXTE_VERSION>
                  </META_SPEC></META>
                  <VISAS><CONTENU><p><br/>{authority}<br/>{(extraAuthority is null ? "" : $"{extraAuthority}<br/>")}Vu les textes applicables,<br/>Arrête :</p></CONTENU></VISAS>
                  <SIGNATAIRES><CONTENU><div><p>{dateLine}</p></div><div><p>Alix Blanc</p></div></CONTENU></SIGNATAIRES>
                </TEXTE_VERSION>
                """);

            if (heading is not null || articleBody is not null)
            {
                var body = articleBody ?? $"{heading}<br/>{Nominee}<br/>M. Noé VERT, chef de cabinet.";
                WriteXml(tar, structurePath, $"""
                    <TEXTELR><META>{Common(TextId, structurePath)}</META><STRUCT><LIEN_ART id="{ArticleId}"/>
                      {(otherArticleBody is null ? "" : $"<LIEN_ART id=\"{otherArticleId}\"/>")}</STRUCT></TEXTELR>
                    """);
                WriteArticle(ArticleId, body);
                if (otherArticleBody is not null)
                {
                    WriteArticle(otherArticleId, otherArticleBody);
                }
            }

            void WriteArticle(string articleId, string body)
            {
                var articlePath = $"article/JORF/ARTI/{articleId}.xml";
                WriteXml(tar, articlePath, $"""
                    <ARTICLE><META>{Common(articleId, articlePath)}</META>
                      <CONTEXTE><TEXTE cid="{TextId}" nature="ARRETE" date_publi="2025-01-09" date_signature="{articleSignedAt}">
                        {(additionalTitleId is null ? "" : $"<TITRE_TXT id_txt=\"{additionalTitleId}\">{versionTitle}</TITRE_TXT>")}
                        {(articleTitle is null ? "" : $"<TITRE_TXT id_txt=\"{TextId}\">{articleTitle}</TITRE_TXT>")}
                      </TEXTE></CONTEXTE>
                      <BLOC_TEXTUEL><CONTENU><p>{body}</p></CONTENU></BLOC_TEXTUEL>
                    </ARTICLE>
                    """);
            }
        }

        var connector = new JorfConnector(new ArchiveClientFactory(buffer.ToArray()), TimeProvider.System);
        var archive = await connector.ReadAsync(Archive, CancellationToken.None);
        var institutional = archive.MeasureArticles!.SingleOrDefault(article => article.ArticleId == ArticleId);
        if (routesPrimeMinisterCabinet is true)
        {
            Assert.NotNull(institutional);
            Assert.Equal(JorfConnector.PrimeMinisterCabinetMeasureKind, institutional.Kind);
            Assert.Equal(versionTitle, institutional.Title);
            Assert.All(archive.Acts, act => Assert.Empty(act.Facts));
        }
        else if (routesPrimeMinisterCabinet is false)
        {
            Assert.Null(institutional);
        }
        if (institutional is not null)
        {
            Assert.True(JorfConnector.IsInstitutionalMeasure(institutional.Kind));
            if (otherArticleBody is not null)
            {
                var otherArticle = Assert.Single(archive.MeasureArticles!, article => article.ArticleId == otherArticleId);
                Assert.Equal(otherArticleBody.Split("<br/>", StringSplitOptions.None), otherArticle.Segments);
                Assert.DoesNotContain(otherArticle.Segments[0], institutional.Segments);
            }
            nominations ??= heading is null ? [] :
            [
                new("Camille ROBIN", "conseillère aménagement, logement et environnement", "2025-01-08", 2, 1),
                new("Noé VERT", "chef de cabinet", null, 3, 1)
            ];
            var response = JsonSerializer.Serialize(new
            {
                facts = nominations.Select(nomination => new
                {
                    article = institutional.ArticleId,
                    kind = "nomination",
                    name = nomination.Name,
                    role = nomination.Role,
                    effective_at = nomination.EffectiveAt,
                    segment = nomination.Segment,
                    scope_segment = nomination.ScopeSegment,
                    scope_end_segment = (int?)null
                })
            });
            var facts = JorfConnector.ReadMeasureResponse(institutional, response);
            archive = archive with
            {
                Acts = archive.Acts.Select(act => act.JorfText == institutional.TextId
                    ? act with { Facts = [.. act.Facts, .. facts] }
                    : act).ToArray()
            };
        }
        return JorfObservations.BuildSnapshot(archive, CancellationToken.None);
    }

    private sealed record InstitutionalNomination(string Name, string Role, string? EffectiveAt, int Segment, int? ScopeSegment = null);

    private static string Common(string id, string path) =>
        $"<META_COMMUN><ID>{id}</ID><ORIGINE>JORF</ORIGINE><URL>{path}</URL><NATURE>ARRETE</NATURE></META_COMMUN>";

    private static void WriteXml(TarWriter tar, string path, string xml)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Prefix + path) { DataStream = content });
    }

    private sealed class ArchiveClientFactory(byte[] archive) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ArchiveHandler(archive));
    }

    private sealed class ArchiveHandler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(archive) });
    }
}
