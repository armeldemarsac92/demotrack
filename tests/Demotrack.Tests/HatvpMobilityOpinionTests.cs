using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpMobilityOpinionTests
{
    private static readonly DateOnly OpinionOn = new(2026, 9, 22);
    private const string Number = "2026-A-203";

    [Fact]
    public void PublishesOnlyFormerPublicOfficesWithTheirOwnEvidence()
    {
        const string page = """
            1 Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Madame Jeanne Durand
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des solidarités a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, collaboratrice parlementaire à l’Assemblée nationale de février 2021 à septembre 2024.
            Auparavant, l’intéressée a occupé, du 1er avril au 23 août 2020, le poste de conseillère spéciale
            chargée des relations avec les élus au sein du cabinet de Monsieur Louis Martin,
            alors ministre délégué auprès du ministre des solidarités, chargé de la santé (JORFARTI000000000001 et JORFTEXT000000000002).
            2. L’intéressée souhaite occuper le poste de cheffe de cabinet de la présidente d’une association.
            I. La saisine
            """;
        var opinion = CatalogueOpinion();
        Assert.True(HatvpMobilityOpinionObservations.IsCandidate(opinion));
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        Assert.Equal(opinion.Evidence.ExternalId, snapshot.PublicationScope);
        Assert.Equal(opinion.ReferenceUrl, snapshot.Document.Url);
        Assert.Null(subject.PlannedMove);
        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(("Jeanne", "Durand"), (person.GivenName, person.FamilyName));
        Assert.Collection(snapshot.Observations.OfType<PositionObservation>(), parliament =>
        {
            Assert.Equal("parliamentary_collaboration", parliament.PositionKind);
            Assert.Equal((new DateOnly(2021, 2, 1), "month", "février 2021"),
                (parliament.EffectiveFrom, parliament.EffectiveFromPrecision, parliament.EffectiveFromRaw));
            Assert.Empty(parliament.Evidence.References);
        }, cabinet =>
        {
            Assert.Equal("ministerial_cabinet", cabinet.PositionKind);
            Assert.Equal((new DateOnly(2020, 4, 1), "day", "1er avril"),
                (cabinet.EffectiveFrom, cabinet.EffectiveFromPrecision, cabinet.EffectiveFromRaw));
            Assert.Equal("Page 1, paragraphe 1, phrase 2", cabinet.Evidence.Locator);
            Assert.Equal(["https://www.legifrance.gouv.fr/jorf/id/JORFARTI000000000001",
                "https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000000002"], cabinet.Evidence.References);
            Assert.Contains(new ObservationWithdrawalKey("document", opinion.ReferenceUrl), cabinet.Evidence.WithdrawalKeys!);
            Assert.Contains(new ObservationWithdrawalKey("document", opinion.Evidence.ExternalId), cabinet.Evidence.WithdrawalKeys!);
        });
    }

    private const string ExactCabinetDates = "du 1er août 2022 au 9 septembre 2024";

    [Theory]
    [InlineData("Durand", "à la")]
    [InlineData("D’Auger", "au projet de")]
    public void PreservesPriorOpinionsThatTheVisasAttributeToTheSameApplicant(string family, string purpose)
    {
        var page = $$"""
            Avis n° 2026-203 du 22 septembre 2026 relatif {{purpose}} mobilité professionnelle de Madame Jeanne {{family}}
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Vu :
            - le code général de la fonction publique ;
            - l’avis n° 2024-12 du 2 février 2024 relatif {{purpose}} mobilité professionnelle de Madame Jeanne {{family}} ;
            - l’avis n° 2024-a-12 du 2 février 2024 relatif {{purpose}} mobilité professionnelle de Madame Jeanne {{family}} ;
            - l’avis n° 2025-23 du 3 mars 2025 relatif à la mobilité professionnelle de Madame Claire {{family}} ;
            - l’avis n° 2026-a-203 du 21 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne {{family}} ;
            - l’avis n° 2026-208 du 25 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne {{family}} ;
            Rend l’avis suivant :
            1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne {{family}}, qui a exercé les fonctions de conseillère technique au sein de son cabinet du 1er août 2022 au 9 septembre 2024.
            2. La Haute Autorité a publié l’avis n° 2025-42 du 6 mars 2025 relatif à la mobilité professionnelle de Madame Jeanne {{family}}.
            I. La saisine
            """;
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(), new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(["hatvp-mobility-opinion:2024-12:2024-02-02"], person.Evidence.References);
        Assert.Equal("Page 1, titre, visas et paragraphe 1", person.Evidence.Locator);
        Assert.Empty(Assert.Single(snapshot.Observations.OfType<PositionObservation>()).Evidence.References);
    }

    private const string PaginatedCabinetIntroduction = """
        1
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Madame Jeanne Durand, qui a exercé les fonctions de conseillère technique au sein de son cabinet du 1er août 2022 au 9 septembre 2024.
        """;

    [Fact]
    public void ReadsThePageOneOfficeWhenPageTwoOpensWithTheApplicantsSecondParagraph()
    {
        const string pageTwo = "  2  \n2. Madame Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations.";
        Assert.Null(HatvpMobilityOpinionConnector.Extract(PaginatedCabinetIntroduction, Number, OpinionOn));

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(PaginatedCabinetIntroduction,
            Number, OpinionOn, page => page == 2 ? pageTwo : throw new InvalidOperationException()));
        var office = Assert.Single(subject.Offices);
        Assert.Equal(("conseillère technique", "cabinet de la ministre des transports", new DateOnly(2022, 8, 1), new DateOnly(2024, 9, 9)),
            (office.Title, office.Organization, office.StartsOn?.Value, office.EndsOn?.Value));
        Assert.Equal("Page 1, paragraphe 1, phrase 1", office.Locator);
        Assert.Equal("Page 2, paragraphe 2, phrase 1", subject.PlannedMove?.Locator);
    }

    [Theory]
    [InlineData("Un autre avis. 2. Madame Durand souhaite rejoindre la société Atelier Nord.")]
    [InlineData("23 septembre 2026\n2. Madame Durand souhaite rejoindre la société Atelier Nord.")]
    [InlineData("2. Madame Claire Durand souhaite rejoindre la société Atelier Nord.")]
    [InlineData("3. Madame Durand souhaite rejoindre la société Atelier Nord.")]
    public void RequiresPageTwoToBeginWithTheApplicantsSecondParagraph(string pageTwo)
    {
        Assert.Null(HatvpMobilityOpinionConnector.Extract(PaginatedCabinetIntroduction, Number, OpinionOn,
            page => page == 2 ? "2\n" + pageTwo : throw new InvalidOperationException()));
    }

    [Fact]
    public void RequiresTheFirstParagraphToBeCompleteOnPageOne()
    {
        var incompletePage = PaginatedCabinetIntroduction.TrimEnd('.');
        Assert.Null(HatvpMobilityOpinionConnector.Extract(incompletePage, Number, OpinionOn,
            _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void KeepsTheOfficeButSuppressesTheCompetingProjectAcrossPages()
    {
        const string pageOneProject = "Madame Jeanne Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations.";
        const string pageTwoProject = "2. Madame Jeanne Durand souhaite désormais rejoindre la société anonyme Atelier Sud en qualité de directrice des opérations.";
        var firstPage = PaginatedCabinetIntroduction + "\n" + pageOneProject;

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(firstPage,
            Number, OpinionOn, _ => "2\n" + pageTwoProject));
        var office = Assert.Single(subject.Offices);
        Assert.Equal(new DateOnly(2024, 9, 9), office.EndsOn?.Value);
        Assert.Null(subject.PlannedMove);
    }

    [Fact]
    public void SuppressesTheCompetingProjectInAnApplicationWithAnExplicitOfficeApposition()
    {
        const string office = "haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique entre le 1er août 2021 et le 6 mai 2024";
        const string project = "relative à l’exercice des fonctions de membre du comité stratégique de la société, Atelier Nord, à l’état de projet.";
        var page = ApplicantPage("au projet de reconversion professionnelle", "Madame Anne-Cécile Lenoir", office)
            .Replace("sur un projet de fonctions de directrice des opérations auprès d’une société.", project, StringComparison.Ordinal);
        var subjectWithSingleProject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Equal("Atelier Nord", subjectWithSingleProject.PlannedMove?.Organization);

        var firstPage = page[..page.LastIndexOf("\n2.", StringComparison.Ordinal)];
        const string secondPage = "2\n2. Madame Lenoir souhaite rejoindre la société anonyme Atelier Sud.";
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(firstPage, Number, OpinionOn, _ => secondPage));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    [Fact]
    public void StopsAtANumberedParagraphOnPageOne()
    {
        var firstPage = PaginatedCabinetIntroduction + "\n  3. Une autre demande a été examinée.";
        Assert.Null(HatvpMobilityOpinionConnector.Extract(firstPage, Number, OpinionOn, _ => throw new InvalidOperationException()));
    }

    private const string SuccessiveCabinetAppointmentPage = """
        1
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Monsieur Jules Leclerc
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Monsieur Jules Leclerc, administrateur de l’État qui a occupé plusieurs emplois de membre de cabinet ministériel.
        L’intéressé a d’abord, du 5 janvier 2022 au 9 mars 2023, exercé les fonctions de conseiller communication,
        relations institutionnelles et territoires au sein du cabinet de Monsieur Louis Martin, alors ministre des transports,
        puis, du 10 mars 2023 au 20 août 2024, celles de conseiller spécial, en charge de la politique de transport et qualité de l’accueil
        au sein du cabinet de Madame Louise Mercier, lorsqu’elle était ministre déléguée auprès du ministre des transports et du ministre
        de l’économie, chargée du commerce et de l’artisanat. Précédemment, du 10 septembre 2019 au 4 janvier 2022
        et sur une demande des ministres des transports et de l’économie, l’intéressé a été chargé d’une mission interministérielle.
        """;

    private const string SuccessiveCabinetAppointmentPageTwo = """
        2
        2. Monsieur Leclerc souhaite rejoindre la société par actions simplifiée Atelier Nord,
        spécialisée dans la formation en ligne, en qualité de vice-président chargé des employeurs et
        des programmes publics.
        I. La saisine
        """;

    [Fact]
    public void ReadsBothDatedAppointmentsAndTheSameApplicantsRestrictedProjectAcrossPages()
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(SuccessiveCabinetAppointmentPage,
            Number, OpinionOn, page => page == 2 ? SuccessiveCabinetAppointmentPageTwo : throw new InvalidOperationException()));
        Assert.Equal(("Jules", "Leclerc"), (subject.GivenName, subject.FamilyName));
        Assert.Collection(subject.Offices, first =>
        {
            Assert.StartsWith("conseiller communication, relations institutionnelles et territoires", first.Title);
            Assert.Equal("cabinet de Monsieur Louis Martin, alors ministre des transports", first.Organization);
            Assert.Equal((new DateOnly(2022, 1, 5), new DateOnly(2023, 3, 9)), (first.StartsOn?.Value, first.EndsOn?.Value));
            Assert.Equal("Page 1, paragraphe 1, phrase 2, proposition 1", first.Locator);
        }, second =>
        {
            Assert.StartsWith("conseiller spécial, en charge de la politique de transport et qualité de l'accueil", second.Title);
            Assert.Equal("cabinet de Madame Louise Mercier, lorsqu'elle était ministre déléguée auprès du ministre des transports " +
                "et du ministre de l'économie, chargée du commerce et de l'artisanat", second.Organization);
            Assert.Equal((new DateOnly(2023, 3, 10), new DateOnly(2024, 8, 20)), (second.StartsOn?.Value, second.EndsOn?.Value));
            Assert.Equal("Page 1, paragraphe 1, phrase 2, proposition 2", second.Locator);
        });
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var project = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        var employer = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(),
            organization => organization.SourceEntityId == project.OrganizationKey);
        Assert.Equal("vice-président chargé des employeurs et des programmes publics", project.Title);
        Assert.Equal(("Atelier Nord", "société par actions simplifiée"), (employer.DisplayName, employer.OriginalType));
        Assert.Equal("Page 2, paragraphe 2, phrase 1", project.Evidence.Locator);
        Assert.Equal(project.Evidence.Locator, employer.Evidence.Locator);
        Assert.False(project.Evidence.IsPublic);
        Assert.False(employer.Evidence.IsPublic);
        Assert.Null(project.EffectiveFrom);
        Assert.Null(project.EffectiveTo);
        Assert.Null(subject.Employment);
    }

    [Theory]
    [InlineData("Atelier Nord", "Atelier Nord ou Atelier Sud")]
    [InlineData("des programmes publics.", "des programmes publics. Il a déjà pris ses fonctions.")]
    [InlineData("des programmes publics.", "des programmes publics puis de directeur général.")]
    public void KeepsBothPublicAppointmentsWhenTheAdjacentProjectIsAmbiguous(string original, string replacement)
    {
        var secondPage = SuccessiveCabinetAppointmentPageTwo.Replace(original, replacement, StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(SuccessiveCabinetAppointmentPage,
            Number, OpinionOn, _ => secondPage));
        Assert.Equal(2, subject.Offices.Length);
        Assert.Null(subject.PlannedMove);
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void KeepsBothPublicAppointmentsWhenThePreviousParagraphIntroducesAnotherProject()
    {
        var firstPage = SuccessiveCabinetAppointmentPage +
            "\nMonsieur Jules Leclerc a également présenté un projet de création d’entreprise.";
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(firstPage,
            Number, OpinionOn, _ => SuccessiveCabinetAppointmentPageTwo));
        Assert.Equal(2, subject.Offices.Length);
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("Monsieur Leclerc", false)]
    [InlineData("Monsieur Jules Leclerc", true)]
    public void RequiresTheFullNameInTheProjectWhenThePreviousParagraphNamesAnotherLeclerc(string name, bool expectsProject)
    {
        var firstPage = SuccessiveCabinetAppointmentPage.Replace("Monsieur Louis Martin", "Monsieur Louis Leclerc", StringComparison.Ordinal);
        var secondPage = SuccessiveCabinetAppointmentPageTwo.Replace("Monsieur Leclerc", name, StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(firstPage,
            Number, OpinionOn, _ => secondPage));
        Assert.Equal(2, subject.Offices.Length);
        Assert.Equal(expectsProject ? "Atelier Nord" : null, subject.PlannedMove?.Organization);
    }

    [Theory]
    [InlineData("du 10 mars 2023", "du 9 mars 2023")]
    [InlineData("du 10 mars 2023", "de mars 2023")]
    [InlineData("au 20 août 2024", "au 20 août 2027")]
    [InlineData("L’intéressé a d’abord", "Monsieur Louis Martin a d’abord")]
    [InlineData("plusieurs emplois de membre de cabinet ministériel.", "plusieurs emplois de membre de cabinet ministériel avec Monsieur Louis Martin.")]
    [InlineData("lorsqu’elle était", "lorsqu’il était")]
    [InlineData("et du ministre\n", "ou du ministre\n")]
    [InlineData("et qualité de l’accueil", "et directeur de l’accueil")]
    public void RejectsAnAmbiguousOrImpreciseSuccessiveCabinetAppointment(string original, string replacement)
    {
        var firstPage = SuccessiveCabinetAppointmentPage.Replace(original, replacement, StringComparison.Ordinal);
        Assert.Null(HatvpMobilityOpinionConnector.Extract(firstPage, Number, OpinionOn, _ => SuccessiveCabinetAppointmentPageTwo));
    }

    [Theory]
    [InlineData("Le ministre délégué auprès de la Première ministre, chargé des relations avec le Parlement",
        "conseillère parlementaire", ", ", $" {ExactCabinetDates}", "du")]
    [InlineData("Le ministre de la transformation et de la fonction publiques", "conseillère parlementaire et discours",
        ", qui a exercé les fonctions de ", $" {ExactCabinetDates}", "du")]
    [InlineData("La ministre des transports", "conseillère technique", ", qui a occupé le poste de ",
        $", {ExactCabinetDates}", "de la")]
    [InlineData("La ministre déléguée auprès du ministre des sports, de la jeunesse et de la vie associative et de la ministre de la culture et du patrimoine, chargée de la lecture et des bibliothèques",
        "conseillère parlementaire et presse", $" qui occupait, {ExactCabinetDates}, le poste de ", "", "de la")]
    [InlineData("La secrétaire d’État auprès du ministre des affaires étrangères, chargée de l’Océanie, du commerce et de la coopération,",
        "conseillère communication, culture et protocole", ", qui a exercé les fonctions de ", $" {ExactCabinetDates}", "de la",
        "D’Auger")]
    public void ReadsAnExactlyDatedCabinetRoleOfTheApplicantFromTheReferringMinister(
        string authority, string title, string introduction, string afterCabinet, string article, string surname = "Durand")
    {
        var page = ReferringCabinetPage(authority, $"Madame Jeanne {surname}",
            $"{introduction}{title} au sein de son cabinet{afterCabinet}", surname);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal((title, "ministerial_cabinet", "ended"), (position.Title, position.PositionKind, position.TemporalStatus));
        Assert.Equal((new DateOnly(2022, 8, 1), "day", "1er août 2022"),
            (position.EffectiveFrom, position.EffectiveFromPrecision, position.EffectiveFromRaw));
        Assert.Equal((new DateOnly(2024, 9, 9), "day", "9 septembre 2024"),
            (position.EffectiveTo, position.EffectiveToPrecision, position.EffectiveToRaw));
        Assert.Equal("Page 1, paragraphe 1, phrase 1", position.Evidence.Locator);
        Assert.Contains(new ObservationWithdrawalKey("document", snapshot.Document.Url), position.Evidence.WithdrawalKeys!);

        Assert.Equal(surname.Replace('’', '\''), subject.FamilyName);
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        Assert.Equal($"cabinet {article} {authority.TrimEnd(',')[3..].Replace('’', '\'')}", organization.DisplayName);
    }

    [Theory]
    [InlineData(", conseillère technique au sein de son cabinet du 1er août au 9 septembre 2024")]
    [InlineData(" qui a exercé, du 1er août au 9 septembre 2024, les fonctions de conseillère technique au sein de son cabinet")]
    [InlineData(", qui a occupé le poste de conseillère technique au sein de son cabinet du 1er août au 9 septembre 2024")]
    public void ReadsTheSharedYearOfAnExactlyDatedCabinetRole(string apposition)
    {
        var page = ReferringCabinetPage("La ministre des transports", "Madame Jeanne Durand", apposition);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var office = Assert.Single(subject.Offices);

        Assert.Equal(new HatvpOfficeDate(new DateOnly(2024, 8, 1), "day", "1er août"), office.StartsOn);
        Assert.Equal(new HatvpOfficeDate(new DateOnly(2024, 9, 9), "day", "9 septembre 2024"), office.EndsOn);
        Assert.Equal("cabinet de la ministre des transports", office.Organization);
    }

    [Theory]
    [InlineData("Le ministre des transports", "Madame Claire Durand", "conseillère parlementaire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports et la ministre de la justice", "Madame Jeanne Durand", "conseillère parlementaire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports ou de la justice", "Madame Jeanne Durand", "conseillère parlementaire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le directeur du cabinet du ministre des transports", "Madame Jeanne Durand", "conseillère parlementaire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "qui a assisté Madame Claire Durand, conseillère parlementaire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "conseillère parlementaire au sein de son cabinet du 1er août 2022 au septembre 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "conseillère parlementaire au sein de son cabinet du 9 septembre au 1er août 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "consultante au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "conseillère du maire au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("Le ministre des transports", "Madame Jeanne Durand", "conseillère parlementaire pressentie mais jamais nommée au sein de son cabinet du 1er août 2022 au 9 septembre 2024")]
    [InlineData("La ministre déléguée auprès du ministre des sports ou de la ministre de la culture, chargée de la lecture", "Madame Jeanne Durand",
        $"qui occupait, {ExactCabinetDates}, le poste de conseillère parlementaire et presse au sein de son cabinet")]
    [InlineData("Le ministre délégué auprès du ministre des sports et du ministre de la culture, chargé de la lecture, et la ministre des transports", "Madame Jeanne Durand",
        $"qui occupait, {ExactCabinetDates}, le poste de conseillère parlementaire et presse au sein de son cabinet")]
    [InlineData("Le ministre délégué auprès du ministre des sports et du ministre de la culture, chargé de la lecture", "Madame Jeanne Durand",
        $"qui occupait, {ExactCabinetDates}, le poste de conseillère parlementaire et cheffe de pôle au sein de son cabinet")]
    [InlineData("Le ministre délégué auprès du ministre des sports et du ministre de la culture, chargé de la lecture", "Madame Jeanne Durand",
        "qui occupait, du 1er août 2022 au septembre 2024, le poste de conseillère parlementaire et presse au sein de son cabinet")]
    public void RequiresOneReferringMinisterAndTheNamedApplicantsOwnExactlyDatedCabinetRole(
        string authority, string applicant, string apposition)
    {
        Assert.Null(HatvpMobilityOpinionConnector.Extract(ReferringCabinetPage(authority, applicant, $", {apposition}"), Number, OpinionOn));
    }

    private const string StartedReferralEmployment = """
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame du Val
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. La ministre déléguée auprès du ministre des sports, chargée de la lecture a saisi la Haute Autorité d’une demande
        d’avis sur la mobilité professionnelle de Madame Jeanne du Val, conseillère chargée du protocole et de la presse
        au sein de son cabinet, du 1er août 2022 au 9 septembre 2024.
        L’intéressée a commencé à exercer une activité dans le secteur privé, depuis le 4 mars 2025, en qualité de
        responsable des publications au sein de la Fédération des Ateliers du Livre, association professionnelle
        regroupant des artisans du livre.
        I. La saisine
        """;

    [Theory]
    [InlineData("")]
    [InlineData(" (périmètre régional)")]
    public void ReadsTheFullApplicantFromTheReferralAndPublishesHerStartedEmployment(string scope)
    {
        var page = StartedReferralEmployment.Replace("responsable des publications", "responsable des publications" + scope,
            StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(
            HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Equal(("Jeanne", "du Val"), (subject.GivenName, subject.FamilyName));

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        Assert.Collection(snapshot.Observations.OfType<PositionObservation>(), cabinet =>
        {
            Assert.Equal(("conseillère chargée du protocole et de la presse", "ended"), (cabinet.Title, cabinet.TemporalStatus));
            Assert.Equal(new DateOnly(2024, 9, 9), cabinet.EffectiveTo);
        }, employment =>
        {
            Assert.Equal(("responsable des publications" + scope, "observed_current"), (employment.Title, employment.TemporalStatus));
            Assert.Equal((new DateOnly(2025, 3, 4), "day", "4 mars 2025"),
                (employment.EffectiveFrom, employment.EffectiveFromPrecision, employment.EffectiveFromRaw));
            Assert.Equal("Page 1, paragraphe 1, phrase 2", employment.Evidence.Locator);
            Assert.True(employment.Evidence.IsPublic);
            Assert.Equal("Fédération des Ateliers du Livre",
                Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), office =>
                    office.SourceEntityId == employment.OrganizationKey).DisplayName);
        });
    }

    [Theory]
    [InlineData("L’intéressée", "Madame Claire du Pré")]
    [InlineData("a commencé à exercer", "souhaite exercer")]
    [InlineData("4 mars 2025", "4 mars 2027")]
    [InlineData("regroupant des artisans du livre.", "regroupant des artisans du livre. Elle a ensuite quitté cet emploi.")]
    [InlineData("regroupant des artisans du livre.", "regroupant des artisans du livre et dont elle a démissionné en juin.")]
    [InlineData("Fédération des Ateliers du Livre,", "Fédération des Ateliers du Livre pour le compte de l’Association des Libraires,")]
    public void KeepsTheDocumentedOfficeWhenTheAdjacentEmploymentIsNotEstablished(string original, string replacement)
    {
        var page = StartedReferralEmployment.Replace(original, replacement, StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void DoesNotPublishStartedEmploymentWithAnUncertainSentenceLocator()
    {
        var page = StartedReferralEmployment
            .Replace("de Madame du Val\n", "de Madame Jeanne du Val\n", StringComparison.Ordinal)
            .Replace("1. La ministre", "1. Le dossier contient les pièces utiles. La ministre", StringComparison.Ordinal)
            .Replace("au sein de son cabinet,", "au sein du cabinet de la ministre de la culture,", StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void KeepsTheDocumentedOfficeWhenALaterSentenceContainsAQuote()
    {
        var page = ReferringCabinetPage("La ministre des transports", "Madame Jeanne Durand",
            $", conseillère technique au sein de son cabinet {ExactCabinetDates}. L’intéressée mentionne « son projet »");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
    }

    [Theory]
    [InlineData("Madame du Val")]
    [InlineData("Madame Jeanne du Pré")]
    public void DoesNotCompleteTheHeadingFromAnUncorroboratedApplicant(string applicant)
    {
        var page = StartedReferralEmployment.Replace("Madame Jeanne du Val,", applicant + ",", StringComparison.Ordinal);
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Fact]
    public void ReadsASecondOfficeAndKeepsTheApplicantsLaterProjectRestricted()
    {
        var page = ReferringCabinetPage("Le ministre des transports", "Madame Jeanne Durand",
            ", qui a exercé les fonctions de conseillère parlementaire et discours au sein de son cabinet du 1er août 2022 au 9 septembre 2024. " +
            "Précédemment, du 5 novembre 2020 au 20 mai 2022, l’intéressée occupait le poste de conseillère parlementaire au sein du cabinet " +
            "de Madame Louise Martin, alors ministre déléguée auprès de la ministre de la transition écologique, chargée du logement. " +
            "Madame Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de responsable des affaires publiques");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        Assert.Equal(2, subject.Offices.Length);
        Assert.Equal(new DateOnly(2020, 11, 5), subject.Offices[1].StartsOn?.Value);
        var plan = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        Assert.False(plan.Evidence.IsPublic);
        Assert.Equal("responsable des affaires publiques", plan.Title);
    }

    [Theory]
    [InlineData(true, "L’intéressée souhaite rejoindre, en qualité de consultante en affaires publiques, la société anonyme Atelier Nord SA, cabinet de conseil en relations publiques et en communication.", "consultante en affaires publiques", "Atelier Nord SA", "société anonyme")]
    [InlineData(true, "L’intéressée souhaite désormais rejoindre, en qualité de consultante en affaires publiques, la société anonyme Atelier Nord SA, cabinet de conseil en relations publiques et en communication.", "consultante en affaires publiques", "Atelier Nord SA", "société anonyme")]
    [InlineData(false, "L’intéressée souhaite rejoindre la société par actions simplifiée (SAS) Atelier Nord, intervenant dans le secteur du conseil en communication et en relations publiques, en qualité de consultante en affaires publiques.", "consultante en affaires publiques", "Atelier Nord", "société par actions simplifiée")]
    [InlineData(false, "L’intéressée souhaite à présent rejoindre la société par actions simplifiée (SAS) Atelier Nord, intervenant dans le secteur du conseil en communication et en relations publiques, en qualité de consultante en affaires publiques.", "consultante en affaires publiques", "Atelier Nord", "société par actions simplifiée")]
    [InlineData(true, "L’intéressée souhaite rejoindre, en qualité de directrice des relations institutionnelles, la société Atelier Nord, spécialisée dans la navigation, la location, ainsi que l’entretien et la réparation de bateaux.", "directrice des relations institutionnelles", "Atelier Nord", "société")]
    [InlineData(false, "L’intéressée souhaite rejoindre la société par actions simplifiée Atelier Nord, spécialisée dans la distribution de matériel médical, en qualité de directrice de la stratégie, de la communication et des partenariats.", "directrice de la stratégie, de la communication et des partenariats", "Atelier Nord", "société par actions simplifiée")]
    public void ReadsDescribedCompanyProjectsAsRestrictedPlans(bool separateParagraph, string project, string title, string company, string type)
    {
        var text = separateParagraph
            ? $" {DatedNamedCabinetSentence}. 2. {project.TrimEnd('.')}"
            : $" {project.TrimEnd('.')}";
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(
            DescribedCompanyProjectPage(text), Number, OpinionOn));
        var office = Assert.Single(subject.Offices);
        Assert.Equal("conseillère presse au sein du cabinet du Premier ministre", office.Title);
        var locator = separateParagraph ? "Page 1, paragraphe 2, phrase 1" : "Page 1, paragraphe 1, phrase 2";
        Assert.Equal(new HatvpPlannedMove(title, company, locator, type), subject.PlannedMove);
        Assert.Null(subject.Employment);

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var plan = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        var employer = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization =>
            organization.SourceEntityId == plan.OrganizationKey);
        Assert.False(plan.Evidence.IsPublic);
        Assert.False(employer.Evidence.IsPublic);
        Assert.Null(plan.EffectiveFrom);
    }

    [Theory]
    [InlineData("souhaite rejoindre, en qualité de consultante, la société Atelier Nord, spécialisée dans la navigation, la location, ainsi que l’entretien de bateaux à compter du 1er août 2026")]
    [InlineData("souhaite rejoindre la société par actions simplifiée Atelier Nord, spécialisée dans la distribution de matériel médical, en qualité de directrice de la stratégie, de la communication et responsable des partenariats")]
    [InlineData("souhaite rejoindre la société par actions simplifiée Atelier Nord, spécialisée dans la distribution de matériel médical, en qualité de directrice de la stratégie, de la communication et consultante indépendante")]
    [InlineData("souhaite rejoindre, en qualité de consultante, la société Atelier Nord, spécialisée dans la navigation, la location, ainsi que créer un cabinet indépendant")]
    [InlineData("souhaite à présent rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations puis de consultante")]
    [InlineData("souhaite à présent rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations à compter du 1er août 2027")]
    [InlineData("souhaite désormais rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations si le contrat est signé")]
    public void RejectsCoordinatedProjectsWithAnAmbiguousScopeOrAStartDate(string project)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(
            DescribedCompanyProjectPage($" L’intéressée {project}"), Number, OpinionOn));
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("souhaite, à présent, rejoindre la société anonyme Atelier Sud en qualité de directrice des opérations", false)]
    [InlineData("souhaite désormais", true)]
    public void DoesNotInferTheFirstProjectWhenTheSecondParagraphOpensWithAnotherIntention(string intention, bool endsAtPageBoundary)
    {
        var page = DescribedCompanyProjectPage(" L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de consultante." +
            $" 2. L’intéressée {intention}");
        if (endsAtPageBoundary)
            page = page[..^".\nI. La saisine".Length];

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("Madame Durand", "10 janvier 2024", true)]
    [InlineData("Madame Louise Durand", "10 janvier 2024", false)]
    [InlineData("Madame Durand", "10 février 2024", false)]
    public void UsesAnExactlyNamedEarlierCabinetFunctionOnlyToAnchorTheProject(string applicant, string end, bool expectsProject)
    {
        var page = DescribedCompanyProjectPage($" {applicant} exerçait auparavant la fonction de conseillère technique au sein du cabinet de " +
            $"Monsieur Louis Martin lorsqu’il était ministre délégué auprès du ministre des sports, chargé des associations, du 20 août 2022 au {end}. " +
            "L’intéressée souhaite rejoindre, en qualité de consultante, la société Atelier Nord, spécialisée dans la navigation, la location, ainsi que l’entretien de bateaux");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Equal(expectsProject ? "Atelier Nord" : null, subject.PlannedMove?.Organization);
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void EarlierCabinetFunctionDoesNotDisambiguateTwoProjects()
    {
        var page = DescribedCompanyProjectPage(" Madame Durand exerçait auparavant la fonction de conseillère technique au sein du cabinet de " +
            "Monsieur Louis Martin lorsqu’il était ministre délégué auprès du ministre des sports, chargé des associations, du 20 août 2022 au 10 janvier 2024. " +
            "L’intéressée souhaite rejoindre la société Atelier Nord en qualité de consultante")
            .Replace("sur la mobilité professionnelle de\n",
                "sur un projet de création d’entreprise et sur la mobilité professionnelle de\n", StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("L’intéressée", "société anonyme Atelier Nord ou Atelier Sud", "cabinet de conseil en communication")]
    [InlineData("L’intéressée", "société anonyme Atelier Nord", "cabinet de conseil en communication ; elle se réserve le choix")]
    [InlineData("L’intéressée", "société anonyme Atelier Nord", "cabinet de conseil en communication à compter du 1er août 2026")]
    [InlineData("L’intéressée", "société anonyme Atelier Nord", "cabinet de conseil en communication si elle obtient une autorisation")]
    [InlineData("L’intéressée", "société anonyme Atelier Nord", "cabinet de conseil en communication à moins que le conseil refuse")]
    [InlineData("L’intéressée", "société Atelier Nord", "cabinet de conseil en communication")]
    [InlineData("Madame Louise Durand", "société anonyme Atelier Nord", "cabinet de conseil en communication")]
    public void RejectsAmbiguousDescribedCompanyProjects(string applicant, string employer, string description)
    {
        var page = DescribedCompanyProjectPage(
            $" 2. {applicant} souhaite rejoindre, en qualité de consultante, la {employer}, {description}");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("2. Madame Jeanne Durand souhaite rejoindre, en qualité de consultante, la société anonyme Atelier Nord, cabinet de conseil en communication")]
    [InlineData("Madame Jeanne Durand souhaite rejoindre la société par actions simplifiée Atelier Nord, intervenant dans le secteur du conseil en communication, en qualité de consultante")]
    public void KeepsTheOfficeWhenAnEarlierNominalProjectMakesTheDescribedCompanyProjectAmbiguous(string project)
    {
        var page = DescribedCompanyProjectPage($" Madame Durand a également présenté un projet de création d’entreprise. {project}");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("Du 10 février 2025 au 1er février 2025", "Madame Durand", "")]
    [InlineData("Du 10 mars 2024 au 9 avril 2024", "Madame Durand", "")]
    [InlineData("Du 1er février 2025 au 10 février 2025", "Madame Martin", "")]
    [InlineData("Du 1er février 2025 au 10 février 2025", "Madame Durand", "Madame Louise Durand a ensuite pris ses fonctions. ")]
    public void RequiresOneExactlyIdentifiedApplicantAndValidDatesForEllipticCabinetContinuity(string period, string applicant, string earlier)
    {
        var page = DescribedCompanyProjectPage(
            $" {earlier}{period}, {applicant} a exercé les mêmes fonctions au sein du cabinet de Monsieur Louis Martin, alors ministre des transports. " +
            "2. L’intéressée souhaite rejoindre, en qualité de consultante, la société anonyme Atelier Nord, cabinet de conseil en communication");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    private const string DatedNamedCabinetSentence = "Du 1er février 2025 au 10 février 2025, Madame Durand a exercé les mêmes fonctions " +
        "au sein du cabinet de Monsieur Louis Martin, alors ministre des transports";

    private static string DescribedCompanyProjectPage(string continuation) => $"""
        Avis n° 2026-203 du 22 septembre 2026
        relatif à la mobilité professionnelle de Madame Jeanne Durand
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. La secrétaire générale du Gouvernement a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
        Madame Jeanne Durand, conseillère presse au sein du cabinet du Premier ministre, du 1er février 2024 au 9 septembre 2024.{continuation}.
        I. La saisine
        """;

    [Theory]
    [InlineData("L’intéressée", "Madame Durand", "Atelier Nord", true, true)]
    [InlineData("Madame Louise Martin", "Madame Durand", "Atelier Nord", false, false)]
    [InlineData("L’intéressée", "Madame Martin", "Atelier Nord", true, false)]
    [InlineData("L’intéressée", "Madame Durand", "Atelier Nord ou Atelier Sud", true, false)]
    public void ReadsAFormerParliamentaryGroupRoleAndOnlyTheApplicantsUnambiguousRestrictedProject(
        string officeHolder, string projectApplicant, string employerName, bool expectsOffice, bool expectsProject)
    {
        var page = ReferringCabinetPage("La ministre des transports", "Madame Jeanne Durand",
            $", conseillère parlementaire au sein de son cabinet {ExactCabinetDates}. " +
            $"{officeHolder} exerçait précédemment, du 5 novembre 2020 au 20 mai 2022, " +
            "des fonctions de collaboratrice de groupe parlementaire à l’Assemblée nationale. " +
            $"{projectApplicant} souhaite rejoindre, en qualité de consultante, la société par actions simplifiée {employerName}, " +
            "spécialisée dans la création audiovisuelle");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Equal(expectsOffice ? 2 : 1, subject.Offices.Length);
        if (expectsOffice)
        {
            var office = subject.Offices[1];
            Assert.Equal("parliamentary_collaboration", office.Kind);
            Assert.Equal("Assemblée nationale", office.Organization);
            Assert.Equal("Page 1, paragraphe 1, phrase 2", office.Locator);
            Assert.Equal((new DateOnly(2020, 11, 5), "day"), (office.StartsOn?.Value, office.StartsOn?.Precision));
            Assert.Equal((new DateOnly(2022, 5, 20), "day"), (office.EndsOn?.Value, office.EndsOn?.Precision));
        }

        if (!expectsProject)
        {
            Assert.Null(subject.PlannedMove);
            return;
        }

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var project = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        var employer = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization =>
            organization.SourceEntityId == project.OrganizationKey);
        Assert.Equal("consultante", project.Title);
        Assert.Equal("Atelier Nord", employer.DisplayName);
        Assert.Null(project.EffectiveFrom);
        Assert.False(project.Evidence.IsPublic);
        Assert.False(employer.Evidence.IsPublic);
    }

    private static string ReferringCabinetPage(string authority, string applicant, string apposition, string surname = "Durand") => $"""
        Avis n° 2026-203 du 22 septembre 2026
        relatif à la mobilité professionnelle de Madame Jeanne {surname}
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. {authority} a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de {applicant}{apposition}.
        I. La saisine
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsFormerRegionalDirectorFromTheApplicantAndNamedRegionalCouncil(bool headingOmitsGivenName)
    {
        var page = ReferringCabinetPage("Le président du conseil régional de Val-des-Ormes", "Madame Jeanne Durand",
            ", administratrice générale, qui a exercé les fonctions de directrice générale des services de la région du 1er avril 2022 au 31 janvier 2026");
        if (headingOmitsGivenName)
            page = page.Replace("professionnelle de Madame Jeanne Durand\n", "professionnelle de Madame Durand\n", StringComparison.Ordinal);

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(), new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal("directrice générale des services", position.Title);
        Assert.Equal("administrative_assignment", position.PositionKind);
        Assert.Equal("ended", position.TemporalStatus);
        Assert.Equal((new DateOnly(2022, 4, 1), "day"), (position.EffectiveFrom, position.EffectiveFromPrecision));
        Assert.Equal((new DateOnly(2026, 1, 31), "day"), (position.EffectiveTo, position.EffectiveToPrecision));
        Assert.True(position.Evidence.IsPublic);
        Assert.Equal("Page 1, paragraphe 1, phrase 1", position.Evidence.Locator);
        Assert.Equal("région de Val-des-Ormes", Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).DisplayName);
    }

    [Theory]
    [InlineData("Le président du conseil régional", "Madame Jeanne Durand", "de la région", "au 31 janvier 2026")]
    [InlineData("Le président du conseil régional de Val-des-Ormes et la présidente du conseil régional de Rive", "Madame Jeanne Durand", "de la région", "au 31 janvier 2026")]
    [InlineData("Le président du conseil régional de Val-des-Ormes", "Madame Louise Durand", "de la région", "au 31 janvier 2026")]
    [InlineData("Le président du conseil régional de Val-des-Ormes", "Madame Jeanne Durand", "du département", "au 31 janvier 2026")]
    [InlineData("Le président du conseil régional de Val-des-Ormes", "Madame Jeanne Durand", "de la région", "au 31 janvier 2027")]
    public void RequiresAnExplicitCompatibleRegionalReferralAndValidDates(string authority, string applicant, string territory, string end)
    {
        var page = ReferringCabinetPage(authority, applicant,
            $", administratrice générale, qui a exercé les fonctions de directrice générale des services {territory} du 1er avril 2022 {end}");

        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Theory]
    [InlineData("Madame Durand", "a rejoint", "", "", true)]
    [InlineData("Madame Durand", "souhaite rejoindre", "", "", false)]
    [InlineData("Madame Martin", "a rejoint", "", "", false)]
    [InlineData("Madame Durand", "a rejoint", ", mais elle a renoncé à y travailler", "", false)]
    [InlineData("Madame Durand", "a rejoint", ", sans jamais y prendre ses fonctions", "", false)]
    [InlineData("Madame Durand", "a rejoint", "", "Elle a quitté la société en février 2024. ", false)]
    public void ReadsACompletedMoveDeclaredByTheActingChair(
        string subjectName, string verb, string qualification, string continuation, bool accepted)
    {
        var page = $"""
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Madame Jeanne Durand
            LE PRESIDENT PAR INTERIM DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. La secrétaire générale du Gouvernement a saisi la Haute Autorité d’une demande d’avis sur la mobilité
            professionnelle de Madame Jeanne Durand, conseillère parlementaire au sein du cabinet du ministre délégué
            auprès de la Première ministre, chargé des relations avec le Parlement, du 6 juillet 2022 au 8 novembre 2023.
            2. Depuis décembre 2023, {subjectName} {verb}, en qualité de directrice des affaires publiques et réglementaires,
            le Groupe Atelier Nord, société anonyme spécialisée dans la restauration{qualification}, après un avis de compatibilité
            avec réserve de la Haute Autorité en date du 23 novembre 2023.
            {continuation}L’intéressée souhaite désormais exercer les fonctions de directrice de la communication au sein de la même société.
            I. La saisine
            """;

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(), new("hash", DateTimeOffset.UtcNow, subject));
        var moves = snapshot.Observations.OfType<PositionObservation>()
            .Where(role => role.PositionKind == "professional_affiliation").ToArray();
        if (!accepted)
        {
            Assert.Empty(moves);
            return;
        }

        var role = Assert.Single(moves);
        Assert.Equal("directrice des affaires publiques et réglementaires", role.Title);
        Assert.Equal("observed_current", role.TemporalStatus);
        Assert.Equal((new DateOnly(2023, 12, 1), "month", "décembre 2023"),
            (role.EffectiveFrom, role.EffectiveFromPrecision, role.EffectiveFromRaw));
        Assert.True(role.Evidence.IsPublic);
    }

    [Theory]
    [InlineData("syndicat professionnel Atelier Nord (AN7)", "syndicat professionnel", "AN7")]
    [InlineData("groupement d’intérêt économique (GIE) Atelier Nord, regroupant divers organismes de santé, de retraite et de prévoyance",
        "groupement d'intérêt économique", null)]
    public void KeepsTheExactProjectEmployerAndLegalFormRestricted(string employer, string legalForm, string? acronym)
    {
        var page = PreviousOfficePage($"L’intéressée souhaite rejoindre le {employer}, en qualité de directrice des opérations.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(), new("hash", DateTimeOffset.UtcNow, subject));

        var role = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        Assert.False(role.Evidence.IsPublic);
        Assert.Equal("directrice des opérations", role.Title);
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(),
            candidate => candidate.SourceEntityId == role.OrganizationKey);
        Assert.Equal(("Atelier Nord", legalForm, acronym, false),
            (organization.DisplayName, organization.OriginalType, organization.Acronym, organization.Evidence.IsPublic));
        Assert.Null(subject.Employment);
    }

    [Fact]
    public void KeepsTheCollectiveProjectWithTheApplicantAfterAnEllipticCabinetClause()
    {
        const string page = """
            Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des sports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, cheffe du cabinet de Monsieur Louis Martin, alors ministre chargé des sports,
            du 7 juillet 2020 au 8 décembre 2021, puis de Madame Lucie Bertrand, alors secrétaire d’État chargée de la santé,
            du 10 janvier au 21 mai 2022. L’intéressée souhaite rejoindre le syndicat professionnel Atelier Nord
            en qualité de directrice générale.
            I. La saisine
            """;
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var office = Assert.Single(subject.Offices);
        Assert.Equal("Page 1, paragraphe 1, phrase 1, proposition 1", office.Locator);
        Assert.Equal("directrice générale", subject.PlannedMove?.Title);

        var competingPerson = page.Replace("puis de Madame Lucie Bertrand,", "puis Madame Lucie Bertrand a rejoint le cabinet,", StringComparison.Ordinal);
        var ambiguous = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(competingPerson, Number, OpinionOn));
        Assert.Equal(office.Title, Assert.Single(ambiguous.Offices).Title);
        Assert.Null(ambiguous.PlannedMove);
    }

    [Theory]
    [InlineData("Madame Durand", "Atelier Nord", true)]
    [InlineData("Madame Claire Durand", "Atelier Nord", false)]
    [InlineData("Madame Durand", "Atelier Sud", false)]
    public void PublishesAnAttestedGieRoleAndRestrictsAProjectOnlyForTheSameApplicantAndEmployer(
        string projectApplicant, string projectEmployer, bool hasProject)
    {
        var page = CurrentGiePage(projectApplicant: projectApplicant, projectEmployer: projectEmployer);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(), new("hash", DateTimeOffset.UtcNow, subject));
        var roles = snapshot.Observations.OfType<PositionObservation>().ToArray();

        Assert.Equal("ministerial_cabinet", Assert.Single(roles, role => role.TemporalStatus == "ended").PositionKind);
        var current = Assert.Single(roles, role => role.TemporalStatus == "observed_current");
        Assert.Equal("directrice des relations institutionnelles", current.Title);
        Assert.Equal(OpinionOn, current.Evidence.ObservedOn);
        Assert.Equal("Page 1, visas et paragraphe 2, phrases 1 et 2", current.Evidence.Locator);
        Assert.True(current.Evidence.IsPublic);
        Assert.Null(current.EffectiveFrom);
        Assert.Null(current.EffectiveTo);
        Assert.Contains(new ObservationWithdrawalKey("document", CatalogueOpinion().ReferenceUrl), current.Evidence.WithdrawalKeys!);
        var organizations = snapshot.Observations.OfType<OrganizationObservation>().ToArray();
        Assert.Equal("Atelier Nord", Assert.Single(organizations, item => item.SourceEntityId == current.OrganizationKey).DisplayName);
        if (!hasProject)
        {
            Assert.DoesNotContain(roles, role => role.TemporalStatus == "planned");
            return;
        }

        var future = Assert.Single(roles, role => role.TemporalStatus == "planned");
        Assert.False(future.Evidence.IsPublic);
        Assert.Equal("directrice du secrétariat aux instances", future.Title);
        Assert.Null(future.EffectiveFrom);
        Assert.False(Assert.Single(organizations, item => item.SourceEntityId == future.OrganizationKey).Evidence.IsPublic);
    }

    [Theory]
    [InlineData("L’intéressée", "exerce actuellement", "Madame Claire Durand", "12 avril 2024")]
    [InlineData("L’intéressée", "exerce actuellement", "Madame Jeanne Durand", "13 avril 2024")]
    [InlineData("Madame Claire Durand", "exerce actuellement", "Madame Jeanne Durand", "12 avril 2024")]
    [InlineData("L’intéressée", "souhaite exercer", "Madame Jeanne Durand", "12 avril 2024")]
    public void RequiresAnActualGieRoleAndTheSameApplicantInTheCitedOpinion(
        string applicant, string verb, string priorApplicant, string priorDate)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(
            CurrentGiePage(applicant, verb, priorApplicant, priorDate), Number, OpinionOn));

        Assert.Single(subject.Offices);
        Assert.Null(subject.Employment);
        Assert.Null(subject.PlannedMove);
    }

    private static string CurrentGiePage(string applicant = "L’intéressée", string verb = "exerce actuellement",
        string priorApplicant = "Madame Jeanne Durand", string priorDate = "12 avril 2024",
        string projectApplicant = "Madame Durand", string projectEmployer = "Atelier Nord") => $"""
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Vu :
        - l’avis n° 2024-185 du {priorDate} relatif à la mobilité professionnelle de {priorApplicant} ;
        Rend l’avis suivant :
        1. Le ministre des sports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Madame Jeanne Durand, qui a occupé, du 15 mai 2023 au 9 janvier 2024, le poste de conseillère
        du cabinet de Monsieur Louis Martin, alors ministre des sports.
        2. {applicant} {verb} les fonctions de directrice des relations institutionnelles au sein du groupement
        d’intérêt économique (GIE) Atelier Nord. Ce projet a fait l’objet d’un avis de compatibilité avec réserve
        de la Haute Autorité en date du 12 avril 2024. {projectApplicant} souhaite désormais occuper le poste de
        directrice du secrétariat aux instances au sein du même GIE {projectEmployer}.
        """;

    [Theory]
    [InlineData("4 février", "", true)]
    [InlineData("31 février", "", false)]
    [InlineData("4 février", ", auprès de Monsieur Martin", false)]
    public void FollowsTheApplicantAfterADatedRoleWithoutAnIdentifiedOrganization(
        string startsOn, string otherPerson, bool continues)
    {
        var page = $"""
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Monsieur Jules Leclerc
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
            Monsieur Jules Leclerc, qui a occupé, du {startsOn} au 9 septembre 2025,
            le poste de conseiller diplomatique, jeunesse et sports au sein de son cabinet{otherPerson}.
            Précédemment, l’intéressé a exercé, du 7 octobre au 23 décembre 2024, les fonctions de conseiller diplomatique
            au sein du cabinet de Monsieur Louis Martin, alors ministre des territoires.
            2. Monsieur Leclerc souhaite rejoindre la société par actions simplifiée Atelier Nord,
            spécialisée en communication, en qualité de consultant.
            I. La saisine
            """;

        var subject = HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn);
        if (!continues)
        {
            Assert.Null(subject);
            return;
        }

        var former = Assert.Single(Assert.IsType<HatvpMobilitySubject>(subject).Offices);
        Assert.Equal("Page 1, paragraphe 1, phrase 2", former.Locator);
        Assert.Equal(new DateOnly(2024, 10, 7), former.StartsOn?.Value);
        Assert.Equal(new HatvpPlannedMove("consultant", "Atelier Nord", "Page 1, paragraphe 2, phrase 1",
            "société par actions simplifiée"), subject.PlannedMove);
    }

    [Fact]
    public void ReadsDatedNamedCabinetsWhenACommaIntroducesTheDates()
    {
        const string page = """
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Madame Jeanne Durand
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. La secrétaire générale du Gouvernement a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
            Madame Jeanne Durand, conseillère presse au sein du cabinet de Monsieur Louis Martin, alors Premier ministre,
            du 17 décembre 2024 au 9 septembre 2025. Auparavant, l’intéressée a occupé le poste de conseillère technique presse
            au sein du cabinet de Monsieur Adrien Mercier, alors Premier ministre, du 9 octobre au 13 décembre 2024.
            I. La saisine
            """;

        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Collection(subject.Offices, newer =>
        {
            Assert.Equal("cabinet de Monsieur Louis Martin, alors Premier ministre", newer.Organization);
            Assert.Equal(new DateOnly(2024, 12, 17), newer.StartsOn?.Value);
        }, earlier =>
        {
            Assert.Equal("cabinet de Monsieur Adrien Mercier, alors Premier ministre", earlier.Organization);
            Assert.Equal(new DateOnly(2024, 10, 9), earlier.StartsOn?.Value);
        });

        var oldTitleAndDates = subject.Offices[0].Title + ",|17 décembre 2024|9 septembre 2025";
        var oldDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(oldTitleAndDates)));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var laterOffice = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            position => position.EffectiveFrom == new DateOnly(2024, 12, 17));
        Assert.Contains(new ObservationWithdrawalKey("observation", $"{snapshot.Document.ExternalId}:office:{oldDigest}"),
            laterOffice.Evidence.WithdrawalKeys!);
    }

    [Theory]
    [InlineData("11 janvier 2024", "elle", "e", "", true)]
    [InlineData("11 mars 2024", "elle", "e", "", false)]
    [InlineData("11 janvier 2024", "elle", "e", ", avant de rejoindre le groupe atelier nord en qualité de directeur financier", false)]
    [InlineData("11 janvier 2024", "elle", "e", " puis, du 1er octobre au 10 novembre 2024, chargée de la culture", false)]
    [InlineData("11 janvier 2024", "il", "", "", false)]
    [InlineData("11 janvier 2024", "elle", "", "", false)]
    public void ReadsSuccessiveCabinetMandatesAsSeparateDatedOffices(
        string firstEnd, string pronoun, string gender, string trailingClause, bool accepted)
    {
        var page = $"""
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Monsieur Jules Leclerc
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des finances a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
            Monsieur Jules Leclerc, administrateur de l’INSEE, qui a exercé, du 1er décembre 2024 au 30 septembre 2025,
            les fonctions de chargé de mission auprès du directeur général d’une agence.
            Précédemment, l’intéressé a exercé les fonctions de directeur du cabinet de Madame Louise Martin,
            du 8 juillet 2022 au {firstEnd}, lorsqu’{pronoun} exerçait les fonctions de ministre délégué{gender} auprès du
            ministre de l’économie, des finances et de la souveraineté industrielle et numérique, chargé{gender} du commerce
            et de l’artisanat puis, du 9 février au 21 septembre 2024, lorsqu’{pronoun} exerçait celles de ministre
            délégué{gender} auprès du ministre de l’économie, des finances et de la souveraineté industrielle et numérique,
            chargé{gender} du tourisme et de la consommation{trailingClause}.
            2. Monsieur Leclerc souhaite rejoindre la société anonyme Atelier Nord en qualité de directeur financier.
            1
            """;

        var subject = HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn);
        if (!accepted)
        {
            Assert.Null(subject);
            return;
        }

        Assert.Collection(Assert.IsType<HatvpMobilitySubject>(subject).Offices, first =>
        {
            Assert.Equal(new DateOnly(2022, 7, 8), first.StartsOn?.Value);
            Assert.Equal(new DateOnly(2024, 1, 11), first.EndsOn?.Value);
            Assert.EndsWith("chargée du commerce et de l'artisanat", first.Organization);
            Assert.Equal("Page 1, paragraphe 1, phrase 2, proposition 1", first.Locator);
        }, second =>
        {
            Assert.Equal((new DateOnly(2024, 2, 9), "9 février"), (second.StartsOn!.Value, second.StartsOn.Raw));
            Assert.Equal(new DateOnly(2024, 9, 21), second.EndsOn?.Value);
            Assert.EndsWith("chargée du tourisme et de la consommation", second.Organization);
            Assert.Equal("Page 1, paragraphe 1, phrase 2, proposition 2", second.Locator);
        });
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var planned = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            position => position.TemporalStatus == "planned");
        Assert.Equal("directeur financier", planned.Title);
        Assert.False(planned.Evidence.IsPublic);
    }

    [Theory]
    [InlineData("11 janvier 2024", "du 9 février au 21 septembre 2024", "", true)]
    [InlineData("11 mars 2024", "du 9 février au 21 septembre 2024", "", false)]
    [InlineData("11 janvier 2024", "du 9 février au 21 septembre 2024", " ou au sein du cabinet de Monsieur Louis Martin, alors ministre des finances", false)]
    [InlineData("11 janvier 2024", "de février à septembre 2024", "", false)]
    [InlineData("11 janvier 2024", "à compter du 9 février 2024", "", false)]
    public void SeparatesSuccessiveNamedCabinetsWhenTheApplicantHeldTheSameDatedFunctions(
        string firstEnd, string secondPeriod, string continuation, bool accepted)
    {
        var page = $"""
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Monsieur Jules Leclerc
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des finances a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
            Monsieur Jules Leclerc, qui a exercé, du 8 juillet 2022 au {firstEnd}, les fonctions de
            directeur de cabinet chargé des relations avec les élus au sein du cabinet de Madame Louise Martin,
            alors ministre de l’économie, des finances et de l’industrie puis, {secondPeriod},
            les mêmes fonctions au sein du cabinet de Madame Jeanne Durand, alors ministre des transports et de la mer{continuation}.
            I. La saisine
            """;

        var subject = HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn);
        if (!accepted)
        {
            Assert.Null(subject);
            return;
        }

        const string title = "directeur de cabinet chargé des relations avec les élus";
        const string firstCabinet = "cabinet de Madame Louise Martin, alors ministre de l'économie, des finances et de l'industrie";
        const string secondCabinet = "cabinet de Madame Jeanne Durand, alors ministre des transports et de la mer";
        var applicant = Assert.IsType<HatvpMobilitySubject>(subject);
        var offices = applicant.Offices;
        Assert.Collection(offices, first =>
        {
            Assert.Equal($"{title} au sein du {firstCabinet}", first.Title);
            Assert.Equal(firstCabinet, first.Organization);
            Assert.Equal((new DateOnly(2022, 7, 8), "day"), (first.StartsOn!.Value, first.StartsOn.Precision));
            Assert.Equal((new DateOnly(2024, 1, 11), "day"), (first.EndsOn!.Value, first.EndsOn.Precision));
            Assert.Equal("Page 1, paragraphe 1, phrase 1, proposition 1", first.Locator);
        }, second =>
        {
            Assert.Equal($"{title} au sein du {secondCabinet}", second.Title);
            Assert.Equal(secondCabinet, second.Organization);
            Assert.Equal((new DateOnly(2024, 2, 9), "day"), (second.StartsOn!.Value, second.StartsOn.Precision));
            Assert.Equal((new DateOnly(2024, 9, 21), "day"), (second.EndsOn!.Value, second.EndsOn.Precision));
            Assert.Equal("Page 1, paragraphe 1, phrase 1, proposition 2", second.Locator);
        });
        var composite = Assert.IsType<HatvpFormerOffice>(offices[0].SupersededComposite);
        Assert.Same(composite, offices[1].SupersededComposite);
        var previousOrganization = $"{firstCabinet} puis, {secondPeriod}, les mêmes fonctions au sein du {secondCabinet}";
        Assert.Equal(previousOrganization, composite.Organization);
        Assert.Equal($"{title} au sein du {previousOrganization}", composite.Title);
        Assert.Equal((offices[0].StartsOn, offices[0].EndsOn), (composite.StartsOn, composite.EndsOn));

        var opinion = CatalogueOpinion();
        var result = new HatvpMobilityOpinion("pdf-sha256", DateTimeOffset.UtcNow, applicant);
        var previous = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, result with
        {
            Subject = applicant with { Offices = [composite] }
        });
        var previousPosition = Assert.Single(previous.Observations.OfType<PositionObservation>());
        var previousOrganizationKey = Assert.Single(previous.Observations.OfType<OrganizationObservation>()).Evidence.ExternalId;
        var current = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, result);
        Assert.All(current.Observations.OfType<PositionObservation>(), position =>
        {
            Assert.Contains(new ObservationWithdrawalKey("observation", previousPosition.Evidence.ExternalId),
                position.Evidence.WithdrawalKeys!);
            Assert.Contains(new ObservationWithdrawalKey("observation", previousOrganizationKey),
                position.Evidence.WithdrawalKeys!);
            Assert.All(previousPosition.Evidence.WithdrawalKeys!, key =>
                Assert.Contains(key, position.Evidence.WithdrawalKeys!));
        });
    }

    [Theory]
    [InlineData("consultante (périmètre international)", true)]
    [InlineData("salariée (périmètre international)", false)]
    [InlineData("consultante (périmètre international ou national)", false)]
    public void KeepsAnExplicitScopeInThePrivateProjectTitle(string role, bool accepted)
    {
        var page = PreviousOfficePage($"L’intéressée souhaite rejoindre la société par actions simplifiée Atelier Nord en qualité de {role}.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Equal(accepted ? role : null, subject.PlannedMove?.Title);
    }

    [Theory]
    [InlineData("L’intéressée", "souhaite rejoindre", "", "", true)]
    [InlineData("Madame Jeanne Durand", "souhaite rejoindre", " (AN1)", ", spécialisée dans la création audiovisuelle", true)]
    [InlineData("Madame Claire Durand", "souhaite rejoindre", "", "", false)]
    [InlineData("Madame Jeanne Durand", "a rejoint", "", "", false)]
    [InlineData("Madame Jeanne Durand", "souhaite rejoindre", "", " ou la société Atelier Sud", false)]
    [InlineData("Madame Jeanne Durand", "souhaite rejoindre", "", " à compter du 1er juin 2024", false)]
    public void ReadsARestrictedProjectWhenTheRolePrecedesTheLegalEmployer(
        string applicant, string intent, string acronym, string description, bool expected)
    {
        var page = PreviousOfficePage($"{applicant} {intent}, en qualité de responsable des affaires publiques, " +
            $"la société anonyme Atelier Nord 1{acronym}{description}.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        if (!expected)
        {
            Assert.Null(subject.PlannedMove);
            return;
        }

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var project = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.TemporalStatus == "planned");
        var employer = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization =>
            organization.SourceEntityId == project.OrganizationKey);
        Assert.Equal("Atelier Nord 1", employer.DisplayName);
        Assert.Equal(acronym.Length == 0 ? null : "AN1", employer.Acronym);
        Assert.Equal("société anonyme", employer.OriginalType);
        Assert.Equal("responsable des affaires publiques", project.Title);
        Assert.Null(project.EffectiveFrom);
        Assert.False(project.Evidence.IsPublic);
        Assert.False(employer.Evidence.IsPublic);
    }

    [Fact]
    public void DoesNotFollowTheApplicantThroughADatedStatementAboutAnotherPerson()
    {
        const string page = """
            Avis n° 2026-203 du 22 septembre 2026
            relatif à la mobilité professionnelle de Monsieur Jules Leclerc
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. La ministre des transports a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
            Monsieur Jules Leclerc, qui précise que son frère Paul Leclerc dirigeait le service de février 2020 à mars 2021.
            Précédemment, Monsieur Leclerc a exercé, du 7 octobre au 23 décembre 2024, les fonctions de conseiller diplomatique
            au sein du cabinet de Monsieur Louis Martin, alors ministre des territoires.
            2. Monsieur Leclerc souhaite rejoindre la société par actions simplifiée Atelier Nord
            en qualité de consultant.
            I. La saisine
            """;

        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Theory]
    [InlineData("L’intéressée", "société anonyme Atelier Nord, spécialisée dans la fabrication et la réparation de vélos,", "Atelier Nord", "société anonyme", null)]
    [InlineData("Madame Durand", "société anonyme Atelier Nord,", "Atelier Nord", "société anonyme", null)]
    [InlineData("Madame Durand", "société anonyme (SA) Atelier Nord", "Atelier Nord", "société anonyme", null)]
    [InlineData("Madame Durand", "société anonyme (SA) Atelier Nord (AN1)", "Atelier Nord", "société anonyme", "AN1")]
    [InlineData("L’intéressée", "société par actions simplifiée unipersonnelle (SASU) Atelier Nord", "Atelier Nord", "société par actions simplifiée", null)]
    [InlineData("L’intéressée", "société anonyme Atelier Nord, agence spécialisée en communication,", "Atelier Nord", "société anonyme", null)]
    [InlineData("Madame Durand", "société Atelier Nord (AN1)", "Atelier Nord (AN1)", "société", null)]
    [InlineData("L’intéressée", "Fédération nationale des métiers du cycle (FNMC), dont l’objet social est la représentation et la défense des entreprises du secteur,", "Fédération nationale des métiers du cycle (FNMC)", "fédération", null)]
    public void RecordsTheNamedApplicantsProjectAsAPrivateDatedClue(string applicant, string organizationText,
        string declaredName, string organizationType, string? acronym)
    {
        var page = PreviousOfficePage(
            $"{applicant} souhaite rejoindre la {organizationText} en qualité de directrice des opérations.");
        var opinion = CatalogueOpinion();
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, new("pdf-sha256", DateTimeOffset.UtcNow, subject));

        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        var former = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => position.Evidence.IsPublic);
        Assert.Equal(("ministerial_cabinet", "ended"), (former.PositionKind, former.TemporalStatus));
        var planned = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => !position.Evidence.IsPublic);
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization => !organization.Evidence.IsPublic);
        Assert.Equal((declaredName, "documented_organization", "private", organizationType, acronym),
            (organization.DisplayName, organization.OrganizationKind, organization.Sector, organization.OriginalType, organization.Acronym));
        var formerLabel = acronym is null ? declaredName : $"{declaredName} ({acronym})";
        var organizationHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ObservationNames.Normalize(formerLabel))));
        var titleHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ObservationNames.Normalize(planned.Title))));
        Assert.Equal($"{snapshot.Document.ExternalId}:planned-organization:{organizationHash}", organization.Evidence.ExternalId);
        Assert.Equal($"{snapshot.Document.ExternalId}:planned-position:{organizationHash}:{titleHash}", planned.Evidence.ExternalId);
        Assert.Empty(organization.RegistryIdentifiers);
        Assert.Equal((person.SourceEntityId, organization.SourceEntityId), (planned.PersonKey, planned.OrganizationKey));
        Assert.Equal(("directrice des opérations", "professional_affiliation", "planned"), (planned.Title, planned.PositionKind, planned.TemporalStatus));
        Assert.Null(planned.EffectiveFrom);
        Assert.Null(planned.EffectiveTo);
        Assert.Null(planned.SourcePublishedOn);
        foreach (var evidence in new[] { planned.Evidence, organization.Evidence })
        {
            Assert.Equal(("Page 1, paragraphe 1, phrase 2", "assertion", OpinionOn),
                (evidence.Locator, evidence.AssertionKind, evidence.ObservedOn));
            Assert.Empty(evidence.References);
            Assert.Equal([
                new ObservationWithdrawalKey("document", opinion.ReferenceUrl),
                new ObservationWithdrawalKey("document", snapshot.Document.ExternalId),
                new ObservationWithdrawalKey("document", opinion.Evidence.ExternalId),
                new ObservationWithdrawalKey("observation", opinion.Evidence.ExternalId),
                new ObservationWithdrawalKey("observation", person.SourceEntityId)
            ], Assert.IsType<ObservationWithdrawalKey[]>(evidence.WithdrawalKeys));
        }
    }

    [Theory]
    [InlineData("Madame Martin souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations.")]
    [InlineData("Monsieur Martin rapporte : « L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations. Une décision est attendue. »")]
    [InlineData("L’intéressée souhaite rejoindre la société anonyme Atelier Nord ou Atelier Sud en qualité de directrice des opérations.")]
    [InlineData("L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations ou de conseillère auprès du groupe Atelier Sud.")]
    [InlineData("L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations. L’intéressée souhaite rejoindre la société anonyme Atelier Sud en qualité de directrice des opérations.")]
    [InlineData("L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de salariée.")]
    [InlineData("L’intéressée souhaite rejoindre la société anonyme en qualité de directrice des opérations.")]
    [InlineData("L’intéressée souhaite rejoindre la Fédération nationale (FN), dont l’objet social est la défense du secteur, en qualité de directrice des opérations.")]
    [InlineData("L’intéressée souhaite rejoindre la Fédération nationale des métiers du cycle (FNMC ou FMC) en qualité de directrice des opérations.")]
    [InlineData("Madame Martin a pris acte de la saisine. L’intéressée souhaite rejoindre la Fédération nationale des métiers du cycle en qualité de directrice des opérations.")]
    [InlineData("L’intéressée occupe le poste de directrice des opérations au sein de la société anonyme Atelier Nord.")]
    [InlineData("Madame Martin a pris acte de la saisine. 2. L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations.")]
    [InlineData("2. Madame Martin souhaite rejoindre la société par actions simplifiée Atelier Nord en qualité de directrice des opérations.")]
    [InlineData("2. Madame Durand souhaite rejoindre la société par actions simplifiée Atelier Nord en qualité de directrice des opérations. Le projet reste à préciser.")]
    [InlineData("Madame Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations. 2. Madame Durand souhaite rejoindre la société par actions simplifiée Atelier Sud en qualité de directrice des opérations.")]
    [InlineData("Madame Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations. 2. L’intéressée souhaite rejoindre la société par actions simplifiée Atelier Sud en qualité de directrice des opérations.")]
    [InlineData("Madame Durand souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations. 2. L’intéressée souhaite rejoindre la société par actions simplifiée Atelier Sud en qualité de directrice des opérations. Le projet reste à préciser.")]
    public void LeavesTheFormerOfficeIntactWhenTheProjectIsMissingAmbiguousOrOutsideTheIntroduction(string text)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(PreviousOfficePage(text), Number, OpinionOn));
        Assert.Single(subject.Offices);
        Assert.Null(subject.PlannedMove);
    }

    [Theory]
    [InlineData("Durand", "", true)]
    [InlineData("Martin", "", false)]
    [InlineData("Durand", " avant que Madame Martin ne lui succède", false)]
    public void AssociatesTheProjectWithTheApplicantNamedInThePreviousOfficeSentence(
        string familyName, string successor, bool belongsToApplicant)
    {
        var page = PreviousOfficePage($"Précédemment, Madame {familyName} occupait, au sein de la Commission des transports, " +
            "les fonctions de chargée de mission, du 19 novembre 2020 au 31 janvier 2022, puis, du 1er février 2022 au 4 juillet 2022, " +
            $"celles d’adjointe à la direction{successor}. " +
            "L’intéressée souhaite rejoindre la société anonyme Atelier Nord en qualité de directrice des opérations.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Single(subject.Offices);
        var expected = belongsToApplicant
            ? new HatvpPlannedMove("directrice des opérations", "Atelier Nord", "Page 1, paragraphe 1, phrase 3", "société anonyme")
            : null;
        Assert.Equal(expected, subject.PlannedMove);
    }

    [Fact]
    public void ReadsAProjectWithTheRoleBeforeASingleShareholderCompany()
    {
        var page = PreviousOfficePage("L’intéressée souhaite rejoindre, en qualité de directrice France, " +
            "la société par actions simplifiée unipersonnelle Atelier Nord, spécialisée dans la fabrication de vélos.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Equal(new HatvpPlannedMove("directrice France", "Atelier Nord", "Page 1, paragraphe 1, phrase 2",
            "société par actions simplifiée"), subject.PlannedMove);
    }

    [Theory]
    [InlineData("l’intéressée", "", "", true)]
    [InlineData("Madame Martin", "", "", false)]
    [InlineData("l’intéressée", "", " puis a proposé un emploi à Madame Martin", false)]
    [InlineData("l’intéressée", " et Madame Martin a exercé les mêmes fonctions", "", false)]
    public void KeepsTheProjectWithTheSameApplicantAfterAnEarlierCabinetRole(
        string applicant, string secondPerson, string differentRole, bool accepted)
    {
        var page = PreviousOfficePage($"Auparavant, du 1er novembre 2021 au 19 mai 2022, {applicant} a exercé les fonctions " +
            $"de cheffe adjointe de cabinet{secondPerson}, chargée des relations avec les élus locaux, au sein du cabinet de Madame de Valmont, " +
            $"lorsque celle-ci était ministre de la transformation et de la fonction publiques{differentRole}. " +
            "L’intéressée souhaite rejoindre, en qualité de directrice des affaires institutionnelles, la société par actions simplifiée Atelier Nord.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Single(subject.Offices);
        Assert.Equal(accepted ? new HatvpPlannedMove("directrice des affaires institutionnelles", "Atelier Nord",
            "Page 1, paragraphe 1, phrase 3", "société par actions simplifiée") : null, subject.PlannedMove);
    }

    [Fact]
    public void ReadsAStandaloneSecondParagraphNamingTheValidatedApplicant()
    {
        var page = PreviousOfficePage("2. Madame Durand souhaite rejoindre la société par actions simplifiée Atelier 7, " +
            "spécialisée en communication et relations publiques, en qualité de consultante.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Single(subject.Offices);
        Assert.Equal(new HatvpPlannedMove("consultante", "Atelier 7", "Page 1, paragraphe 2, phrase 1", "société par actions simplifiée"),
            subject.PlannedMove);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsTheRestrictedProjectAfterTheApplicantsRetrospectiveCareerSummary(bool programWasSecond)
    {
        const string program = "chargée de mission pour le programme Vélo !";
        const string developmentRole = "directrice du développement de l’Espace Sud";
        var firstActivity = programWasSecond ? developmentRole : program;
        var secondActivity = programWasSecond ? program : developmentRole + ".";
        var page = PreviousOfficePage($"""
            L’intéressée occupait précédemment, à compter du 17 juillet 2020, les fonctions de conseillère presse au sein du même cabinet.
            Depuis la cessation de ses fonctions publiques, Madame Durand a exercé, après avis de la Haute Autorité, plusieurs activités,
            d’abord en qualité de {firstActivity}, puis en qualité de {secondActivity}
            2. Madame Durand souhaite à présent rejoindre la société par actions simplifiée (SAS) Atelier 7,
            spécialisée dans la fabrication de vélos, en qualité de directrice des opérations du groupe.
            """).Replace("I. La saisine", "", StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Single(subject.Offices);
        Assert.Null(subject.Employment);
        Assert.Equal(new HatvpPlannedMove("directrice des opérations du groupe", "Atelier 7", "Page 1, paragraphe 2, phrase 1",
            "société par actions simplifiée"), subject.PlannedMove);
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        var office = Assert.Single(positions, position => position.Evidence.IsPublic);
        Assert.Equal(("ministerial_cabinet", "ended"), (office.PositionKind, office.TemporalStatus));
        var project = Assert.Single(positions, position => !position.Evidence.IsPublic);
        Assert.Equal(("directrice des opérations du groupe", "planned"), (project.Title, project.TemporalStatus));
    }

    [Theory]
    [InlineData("Madame Legrand", "", "", "Atelier 7", "")]
    [InlineData("Madame Claire Durand", "", "", "Atelier 7", "")]
    [InlineData("Madame Durand", "Madame Claire Durand a relaté son départ. ", "", "Atelier 7", "")]
    [InlineData("Madame Durand", "Mme Claire Durand a relaté son départ. ", "", "Atelier 7", "")]
    [InlineData("Madame Durand", "", " auprès de Madame Legrand", "Atelier 7", "")]
    [InlineData("Madame Durand", "«, ", "»", "Atelier 7", "")]
    [InlineData("Madame Durand", "", "", "Atelier 7 ou Atelier 8", "")]
    [InlineData("Madame Durand", "", "", "Atelier 7 ainsi qu’Atelier 8", "")]
    [InlineData("Madame Durand", "", "", "Atelier 7", " sous réserve de l’accord du conseil")]
    [InlineData("Madame Durand", "", "", "Atelier 7", ". Madame Durand souhaite également rejoindre Atelier 8")]
    public void KeepsTheProjectUnresolvedWhenTheCareerSummaryOrTheProjectIsAmbiguous(
        string careerSubject, string precedingText, string roleDetails, string company, string projectDetails)
    {
        var page = PreviousOfficePage($"""
            {precedingText}Depuis la cessation de ses fonctions publiques, {careerSubject} a exercé, après avis de la Haute Autorité,
            plusieurs activités, d’abord en qualité de chargée de mission, puis en qualité de directrice du développement{roleDetails}.
            2. Madame Durand souhaite à présent rejoindre la société par actions simplifiée (SAS) {company},
            spécialisée dans la fabrication de vélos, en qualité de directrice des opérations{projectDetails}.
            """);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        Assert.Single(subject.Offices);
        Assert.Null(subject.Employment);
        Assert.Null(subject.PlannedMove);
    }

    [Fact]
    public void ReadsTheAssociationProjectWithAnApplicantNamedBeforeTheFormerOffice()
    {
        const string page = """
            Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
            LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
            Rend l’avis suivant :
            1. Le ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, qui a, du 1er avril 2021 au 23 août 2022, exercé les fonctions de conseillère spéciale
            et affaires parlementaires au sein du cabinet de Madame Louise Martin, alors ministre déléguée auprès du Premier ministre,
            chargée des sports et porte-parole du Gouvernement. Précédemment, l’intéressée a occupé, du 19 novembre 2019 au 31 mars 2021,
            le poste de conseillère parlementaire au sein du cabinet de Madame Louise Martin, alors ministre déléguée auprès du Premier ministre,
            chargée des sports et porte-parole du Gouvernement.
            2. L’intéressée souhaite rejoindre l’Association des métiers du cycle (AMC), association professionnelle qui
            rassemble les syndicats et les organisations régionales de l’artisanat, en qualité de directrice des affaires publiques.
            I. La saisine
            """;
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Collection(subject.Offices, newer =>
        {
            Assert.Equal("ministerial_cabinet", newer.Kind);
            Assert.Equal(new DateOnly(2021, 4, 1), newer.StartsOn?.Value);
            Assert.Equal(new DateOnly(2022, 8, 23), newer.EndsOn?.Value);
        }, earlier =>
        {
            Assert.Equal("ministerial_cabinet", earlier.Kind);
            Assert.Equal(new DateOnly(2019, 11, 19), earlier.StartsOn?.Value);
            Assert.Equal(new DateOnly(2021, 3, 31), earlier.EndsOn?.Value);
        });

        Assert.Equal(new HatvpPlannedMove("directrice des affaires publiques", "Association des métiers du cycle (AMC)",
            "Page 1, paragraphe 2, phrase 1", "association"), subject.PlannedMove);
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var planned = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => !position.Evidence.IsPublic);
        Assert.Equal("planned", planned.TemporalStatus);
        Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization => !organization.Evidence.IsPublic);
    }

    [Fact]
    public void DoesNotPublishAMobilityProjectAsPartOfAFormerOffice()
    {
        const string page = """
            Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
            LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
            Rend l’avis suivant :
            1. Le ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, qui a, du 1er avril 2021 au 23 août 2022, exercé les fonctions de conseillère presse
            au sein du cabinet de Madame Louise Martin, alors ministre de la cohésion et projette de rejoindre le groupe Atelier Nord.
            I. La saisine
            """;

        var subject = HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn);

        Assert.Empty(subject?.Offices ?? []);
    }

    [Fact]
    public void ReadsAnExplicitBranchInTheOpinionAnalysisAndKeepsTheRolePlanned()
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(PlannedInstitutePage(),
            Number, OpinionOn, _ => """
                2
                3. La Haute Autorité se prononce sur la demande.
                II. La compatibilité de l’activité envisagée avec les fonctions publiques exercées
                au cours des trois dernières années
                4. Créée en 1991, l’association Atelier Nord représente les professionnels.
                L’IPR est une branche d’Atelier Nord qui a pour objet d’aider les professionnels.
                """));

        Assert.Equal(new HatvpPlannedMove("directrice générale de l'Institut de la prévention routière (IPR)", "Atelier Nord",
            "Page 1, paragraphe 2, phrase 1", "association"), subject.PlannedMove);
        Assert.Equal(new HatvpDocumentedBranch("Institut de la prévention routière", "IPR", "Atelier Nord",
            "Page 1, paragraphe 2, phrase 1 ; Page 2, paragraphe 4, phrase 2"), subject.Branch);
        Assert.Null(subject.Employment);

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var affiliation = Assert.Single(snapshot.Observations.OfType<RelationshipObservation>());
        Assert.Equal("PART_OF", affiliation.RelationshipType);
        Assert.True(affiliation.Evidence.IsPublic);
        Assert.Equal(subject.Branch!.Locator, affiliation.Evidence.Locator);
        var organizations = snapshot.Observations.OfType<OrganizationObservation>().ToArray();
        var branch = Assert.Single(organizations, organization => organization.SourceEntityId == affiliation.SubjectKey);
        Assert.Equal(("Institut de la prévention routière (IPR)", "branche", true),
            (branch.DisplayName, branch.OriginalType, branch.Evidence.IsPublic));
        var parent = Assert.Single(organizations, organization => organization.SourceEntityId == affiliation.ObjectKey);
        Assert.Equal(("Atelier Nord", "association", true), (parent.DisplayName, parent.OriginalType, parent.Evidence.IsPublic));
        var move = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            position => position.PositionKind == "professional_affiliation");
        Assert.Equal("planned", move.TemporalStatus);
        Assert.False(move.Evidence.IsPublic);
        var plannedHost = Assert.Single(organizations, organization => organization.SourceEntityId == move.OrganizationKey);
        Assert.Equal("Atelier Nord", plannedHost.DisplayName);
        Assert.False(plannedHost.Evidence.IsPublic);
    }

    [Theory]
    [InlineData("II. Les fonctions publiques", "Atelier Nord", "L’IPR est une branche d’Atelier Nord.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord Ouest", "L’IPR est une branche d’Atelier Nord.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord", "L’IPRF est une branche d’Atelier Nord.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord", "L’IPR est une branche d’Atelier Nord Ouest.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord", "L’IPR n’est pas une branche d’Atelier Nord.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord", "L’IPR pourrait devenir une branche d’Atelier Nord.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord", "« L’IPR est une branche d’Atelier Nord. »")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord",
        "L’IPR est une branche d’Atelier Nord. 5. L’IPR est aussi une branche de Rives Sud.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord",
        "L’IPR est une branche d’Atelier Nord. Cette branche a depuis été détachée de l’association.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord",
        "L’IPR est une branche d’Atelier Nord. 5. Cette branche a depuis été détachée de l’association.")]
    [InlineData("II. La compatibilité de l’activité envisagée", "Atelier Nord",
        "L’IPR est une branche d’Atelier Nord qui a pour objet d’aider les membres mais qui en sera détachée.")]
    public void RequiresAnUnambiguousAffirmativeAffiliationBetweenTheSameEntitiesInTheAnalysis(
        string heading, string describedAssociation, string declaration)
    {
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(PlannedInstitutePage(),
            Number, OpinionOn, _ => $"{heading} 4. L’association {describedAssociation} représente les professionnels. {declaration}"));

        Assert.NotNull(subject.PlannedMove);
        Assert.Null(subject.Branch);
    }

    [Fact]
    public void DoesNotResolveAnAbbreviationSharedWithAnotherInstituteInTheOpinion()
    {
        var page = PlannedInstitutePage().Replace("I. La saisine",
            "I. La saisine. 3. L’avis mentionne aussi l’Institut de la promotion régionale (IPR).", StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn,
            _ => "II. La compatibilité de l’activité envisagée 4. L’association Atelier Nord représente les professionnels. " +
                 "L’IPR est une branche d’Atelier Nord."));

        Assert.NotNull(subject.PlannedMove);
        Assert.Null(subject.Branch);
    }

    [Theory]
    [InlineData("auprès de", "l’intéressée", "Madame Durand", "prévention et sécurité")]
    [InlineData("à", "Madame Jeanne Durand", "Madame Jeanne Durand", "prévention, sécurité et mobilité")]
    public void ReadsTheAdvisoryOfficeWhenTheOpinionConfirmsCabinetEmploymentAndNamesTheSameMinister(
        string attachment, string adviser, string confirmedApplicant, string responsibilities)
    {
        var page = NamedAdviserPage($"{adviser} a exercé, du 1er août 2022 au 5 mars 2024, " +
            $"les fonctions de conseillère {responsibilities} {attachment} Madame Louise Martin, ministre des transports.");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn,
            index => index == 2 ? NamedCabinetEmploymentPage(confirmedApplicant) : CabinetRestrictionPage(confirmedApplicant, "Madame Louise Martin")));

        var office = Assert.Single(subject.Offices);
        Assert.Equal(($"conseillère {responsibilities}", "cabinet de Madame Louise Martin, alors ministre des transports", "ministerial_cabinet"),
            (office.Title, office.Organization, office.Kind));
        Assert.Equal(new HatvpOfficeDate(new DateOnly(2022, 8, 1), "day", "1er août 2022"), office.StartsOn);
        Assert.Equal(new HatvpOfficeDate(new DateOnly(2024, 3, 5), "day", "5 mars 2024"), office.EndsOn);
        Assert.Equal("Page 1, paragraphe 1, phrase 2 ; Page 2, paragraphe 4, phrase 1 ; Page 3, paragraphe 11", office.Locator);
        Assert.Equal(new HatvpPlannedMove("directrice générale de l'Institut de la prévention routière (IPR)", "Atelier Nord",
            "Page 1, paragraphe 1, phrase 3", "association"), subject.PlannedMove);
        Assert.Null(subject.Employment);

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var move = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position => !position.Evidence.IsPublic);
        Assert.Equal("planned", move.TemporalStatus);
        var association = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>(), organization => !organization.Evidence.IsPublic);
        Assert.Equal("Atelier Nord", association.DisplayName);
    }

    [Theory]
    [InlineData("3. La loi vise tout agent qui a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.")]
    [InlineData("4. Madame Claire Durand a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.")]
    [InlineData("4. Madame Durand n’a pas occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.")]
    [InlineData("3. Madame Claire Durand a pris acte de la saisine. 4. Madame Durand a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.")]
    [InlineData("II. Les fonctions publiques. 4. Madame Durand a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.")]
    [InlineData("4. Madame Durand a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années. Elle relevait du cabinet du ministre de la justice et n’a jamais appartenu au cabinet de la ministre des transports.")]
    public void RejectsAnAdvisershipWithoutTheApplicantsOwnExplicitCabinetConfirmation(string confirmation)
    {
        var page = NamedAdviserPage("l’intéressée a exercé, du 1er août 2022 au 5 mars 2024, " +
            "les fonctions de conseillère prévention et sécurité auprès de Madame Louise Martin, ministre des transports.");

        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn,
            index => index == 2 ? confirmation + " II. La compatibilité de l’activité envisagée" : CabinetRestrictionPage("Madame Durand", "Madame Louise Martin")));
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Theory]
    [InlineData("Madame Claire Durand", "Madame Louise Martin", "", "")]
    [InlineData("Madame Durand", "Madame Louise Bertrand", "", "")]
    [InlineData("Madame Durand", "Madame Louise Martin", " 2. Madame Durand a aussi été conseillère au cabinet du ministre de la justice.", "")]
    [InlineData("Madame Durand", "Madame Louise Martin", "", "10. Madame Claire Durand a pris acte de la saisine. ")]
    public void RequiresEvidenceConnectingTheApplicantToTheSameCabinetWithoutCompetingAssignments(
        string restrictedApplicant, string restrictedMinister, string firstPageContinuation, string thirdPagePrecedingText)
    {
        var page = NamedAdviserPage("l’intéressée a exercé, du 1er août 2022 au 5 mars 2024, " +
            "les fonctions de conseillère prévention et sécurité auprès de Madame Louise Martin, ministre des transports.") + firstPageContinuation;

        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn,
            index => index == 2 ? NamedCabinetEmploymentPage("Madame Durand") :
                thirdPagePrecedingText + CabinetRestrictionPage(restrictedApplicant, restrictedMinister)));
    }

    [Theory]
    [InlineData("Madame Louise Durand", "1er août 2022", "coordinatrice des infrastructures", "conseillère prévention")]
    [InlineData("l’intéressée", "août 2022", "coordinatrice des infrastructures", "conseillère prévention")]
    [InlineData("l’intéressée", "1er août 2022", "coordinatrice du cabinet", "conseillère prévention")]
    [InlineData("l’intéressée", "1er août 2022", "coordinatrice des infrastructures", "conseillère prévention et directrice des opérations")]
    [InlineData("l’intéressée", "1er août 2022", "coordinatrice des infrastructures", "conseillère prévention et déléguée interministérielle")]
    public void RequiresOneExactlyDatedEarlierFunctionAndUnambiguousContinuityWithTheIdentifiedApplicant(
        string adviser, string startDate, string currentRole, string earlierRole)
    {
        var page = NamedAdviserPage($"{adviser} a exercé, du {startDate} au 5 mars 2024, " +
            $"les fonctions de {earlierRole} auprès de Madame Louise Martin, ministre des transports.", currentRole);
        Func<int, string> readConfirmation = _ => throw new InvalidOperationException("Une première page ambiguë ne justifie pas la lecture de la deuxième.");

        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn, readConfirmation));
    }

    [Theory]
    [InlineData("l’intéressée", false)]
    [InlineData("Madame Durand", false)]
    [InlineData("Madame Jeanne Durand", true)]
    public void RequiresTheFullNameToRestoreAttributionAfterAnotherPersonWithTheSameSurname(string applicant, bool anchored)
    {
        var page = PreviousOfficePage($"""
            Madame Louise Durand a pris acte de la saisine. Précédemment, {applicant} a occupé, du 19 novembre 2019 au 31 mars 2021,
            le poste de conseillère parlementaire au sein du cabinet de Madame Louise Martin, alors ministre chargée des sports.
            2. L’intéressée souhaite rejoindre l’Association des métiers du cycle (AMC), association professionnelle qui
            rassemble les syndicats et les organisations régionales de l’artisanat, en qualité de directrice des affaires publiques.
            """);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Equal("Page 1, paragraphe 1, phrase 1", subject.Offices[0].Locator);
        Assert.Equal(anchored ? 2 : 1, subject.Offices.Length);
        Assert.Equal(anchored, subject.PlannedMove is not null);
    }

    [Theory]
    [InlineData("Résumé de l’avis n° 2026-203", "Madame X", "ancienne directrice du cabinet du ministre")]
    [InlineData("Avis n° 2026-204", "Madame Jeanne Durand", "ancienne directrice du cabinet du ministre")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "qui souhaite occuper le poste de cheffe du cabinet du ministre")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "qui a assisté Monsieur Louis Martin, conseiller puis directeur du cabinet du ministre de janvier 2019 à mars 2020")]
    [InlineData("Avis n° 2026-203", "Madame Jeanne Durand", "ancienne directrice des relations avec le cabinet du ministre")]
    public void RequiresNamedSubjectAndExplicitFormerOffice(string header, string person, string role)
    {
        var page = $"""
            1 {header} du 22 septembre 2026 relatif à la mobilité professionnelle de {person}
            LE PRESIDENT DE LA HAUTE AUTORITE,
            Rend l’avis suivant :
            1. Le ministre des solidarités a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de {person}, {role}.
            2. Cette activité est envisagée.
            """;
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Fact]
    public void RequiresTheNamedSubjectAgainInASeparateClause()
    {
        const string page = """
            1 Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
            LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
            Rend l’avis suivant :
            1. Le ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
            de Madame Jeanne Durand, directrice-adjointe du cabinet de la secrétaire d’État chargée de la citoyenneté
            du 16 août 2022 au 31 mai 2023, puis Monsieur Louis Martin a occupé le poste de directeur du cabinet du ministre
            de juin 2023 à août 2024. Auparavant, du 1er février 2019 au 17 janvier 2021, Madame Jeanne Durand occupait
            les fonctions de chargée de mission au sein du ministère de l’intérieur.
            2. Cette activité est envisagée.
            """;
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Collection(subject.Offices, cabinet =>
        {
            Assert.Equal("ministerial_cabinet", cabinet.Kind);
            Assert.Equal("Page 1, paragraphe 1, phrase 1, proposition 1", cabinet.Locator);
        }, administration =>
        {
            Assert.Equal("administrative_assignment", administration.Kind);
            Assert.Equal("Page 1, paragraphe 1, phrase 2", administration.Locator);
        });
    }

    [Theory]
    [InlineData("au projet de reconversion professionnelle")]
    [InlineData("au projet de mobilité professionnelle")]
    [InlineData("à la reconversion professionnelle")]
    public void ReadsTheDatedPublicOfficeOfTheNamedApplicant(string purpose)
    {
        var page = ApplicantPage(purpose, "Madame Anne-Cécile Lenoir",
            "haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique entre le 1er août 2021 et le 6 mai 2024");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Equal(("Anne-Cécile", "Lenoir"), (subject.GivenName, subject.FamilyName));

        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(CatalogueOpinion(),
            new("pdf-sha256", DateTimeOffset.UtcNow, subject));
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal("haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique",
            position.Title);
        Assert.Equal(("administrative_assignment", "ended"), (position.PositionKind, position.TemporalStatus));
        Assert.Equal((new DateOnly(2021, 8, 1), "day", "1er août 2021"),
            (position.EffectiveFrom, position.EffectiveFromPrecision, position.EffectiveFromRaw));
        Assert.Equal((new DateOnly(2024, 5, 6), "day", "6 mai 2024"),
            (position.EffectiveTo, position.EffectiveToPrecision, position.EffectiveToRaw));
        Assert.Equal("Page 1, paragraphe 1, phrase 1", position.Evidence.Locator);
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        Assert.Equal("ministre de la transition écologique", organization.DisplayName);
    }

    [Theory]
    [InlineData("Madame Louise Lenoir", "entre le 1er août 2021 et le 6 mai 2024")]
    [InlineData("Madame Anne-Cécile Lenoir", "depuis le 1er août 2021")]
    [InlineData("Madame Anne-Cécile Lenoir", "entre le 1er août 2021 et le 31 février 2024")]
    [InlineData("Madame Anne-Cécile Lenoir", "entre le 1er août 2021 et le 6 mai 2027")]
    public void RequiresTheExactNamedApplicantAndAValidPastOfficePeriod(string applicant, string dates)
    {
        const string role = "haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique";
        var page = ApplicantPage("au projet de reconversion professionnelle", applicant, $"{role} {dates}");
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Fact]
    public void RequiresAPublicAttachmentAndAnExplicitApplicationForAnOpinion()
    {
        const string role = "haute-commissaire à la prévention des inondations, déléguée auprès de la directrice des opérations entre le 1er août 2021 et le 6 mai 2024";
        var page = ApplicantPage("au projet de reconversion professionnelle", "Madame Anne-Cécile Lenoir", role);
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));

        var otherLetter = page.Replace("directrice des opérations", "ministre de la transition écologique", StringComparison.Ordinal)
            .Replace("a saisi la Haute Autorité pour la transparence de la vie publique d’une demande d’avis",
                "a écrit à la Haute Autorité pour la transparence de la vie publique", StringComparison.Ordinal);
        Assert.Null(HatvpMobilityOpinionConnector.Extract(otherLetter, Number, OpinionOn));
    }

    [Fact]
    public void ReadsAnExplicitProposedCompanyRoleInTheNamedApplicationWithoutInferringItsLegalForm()
    {
        const string role = "haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique entre le 1er août 2021 et le 6 mai 2024";
        var page = ApplicantPage("au projet de reconversion professionnelle", "Madame Anne-Cécile Lenoir", role)
            .Replace("sur un projet de fonctions de directrice des opérations auprès d’une société.",
                "relative à l’exercice des fonctions de membre du comité stratégique de la société, Atelier Nord, à l’état de projet.",
                StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        Assert.Equal(new HatvpPlannedMove("membre du comité stratégique", "Atelier Nord", "Page 1, paragraphe 1, phrase 1"),
            subject.PlannedMove);
    }

    [Fact]
    public void DoesNotAttributeAnAccompanyingPersonsOfficeToTheApplicant()
    {
        const string role = "directrice du cabinet du ministre de la santé, accompagnée de Monsieur Louis Martin, directeur du cabinet du ministre de l’intérieur entre le 1er août 2021 et le 6 mai 2024";
        var page = ApplicantPage("au projet de reconversion professionnelle", "Madame Anne-Cécile Lenoir", role);
        Assert.Null(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
    }

    [Fact]
    public void KeepsTheOfficeIdentityAcrossRawTextChangesAndRetainsTheLegacyWithdrawal()
    {
        var opinion = CatalogueOpinion();
        const string title = "Conseillère du cabinet du ministre";
        var office = new HatvpFormerOffice(title, "cabinet du ministre", "ministerial_cabinet", "Page 1",
            new HatvpOfficeDate(new DateOnly(2020, 4, 1), "day", "1er avril"),
            new HatvpOfficeDate(new DateOnly(2020, 8, 23), "day", "23 août 2020"), []);
        var edition = new HatvpMobilityOpinion("same-pdf", DateTimeOffset.UtcNow, new("Jeanne", "Durand", [office]));
        var first = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, edition);
        var updatedOffice = office with
        {
            Title = "conseillere du cabinet du ministre",
            StartsOn = office.StartsOn! with { Raw = "1 avril 2020" }
        };
        var second = HatvpMobilityOpinionObservations.BuildSnapshot(opinion with { OpinionOn = OpinionOn.AddDays(1) },
            edition with { Subject = edition.Subject! with { Offices = [updatedOffice] } });

        var firstPosition = Assert.Single(first.Observations.OfType<PositionObservation>());
        var secondPosition = Assert.Single(second.Observations.OfType<PositionObservation>());
        Assert.Equal(firstPosition.Evidence.ExternalId, secondPosition.Evidence.ExternalId);
        var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{title}|1er avril|23 août 2020")));
        var legacyKey = $"{first.Document.ExternalId}:office:{legacyHash}";
        Assert.NotEqual(legacyKey, firstPosition.Evidence.ExternalId);
        Assert.Contains(new ObservationWithdrawalKey("observation", legacyKey), firstPosition.Evidence.WithdrawalKeys!);
        Assert.Equal($"rules:{HatvpMobilityOpinionObservations.MappingVersion}:2026-09-22", first.Document.Version);
        Assert.Equal($"rules:{HatvpMobilityOpinionObservations.MappingVersion}:2026-09-23", second.Document.Version);
        Assert.Equal(first.Document.Sha256, second.Document.Sha256);
    }

    private static string ApplicantPage(string purpose, string applicant, string office) => $"""
        Avis n° 2026-203 du 22 septembre 2026 relatif {purpose} de Madame Anne-Cécile Lenoir
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. {applicant}, {office}, a saisi la Haute Autorité pour la transparence de la vie publique d’une demande d’avis
        sur un projet de fonctions de directrice des opérations auprès d’une société.
        2. La société intervient dans le conseil.
        """;

    private static string PreviousOfficePage(string text) => $"""
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. Le ministre a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Madame Jeanne Durand, ancienne conseillère du cabinet de Monsieur Louis Martin, alors ministre chargé des sports.
        {text}
        I. La saisine
        """;

    private static string NamedAdviserPage(string advisory, string currentRole = "coordinatrice des infrastructures") => $"""
        Avis n° 2026-203 du 22 septembre 2026 relatif à la mobilité professionnelle de Madame Jeanne Durand
        LA HAUTE AUTORITE POUR LA TRANSPARENCE DE LA VIE PUBLIQUE,
        Rend l’avis suivant :
        1. Le ministre de l’aménagement a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle
        de Madame Jeanne Durand, qui exerce les fonctions de {currentRole} au sein du service
        des réseaux du commissariat général au développement durable depuis le 6 mars 2024. Précédemment, {advisory}
        Madame Durand souhaite rejoindre l’association Atelier Nord en qualité de directrice générale de l’Institut de la prévention routière (IPR).
        I. La saisine
        """;

    private static string PlannedInstitutePage() => PreviousOfficePage(
        "2. Madame Jeanne Durand souhaite rejoindre l’association Atelier Nord en qualité de directrice générale de l’Institut de la prévention routière (IPR).");

    private static string NamedCabinetEmploymentPage(string applicant) => $"""
        3. La Haute Autorité se prononce sur la demande.
        4. {applicant} a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années.
        II. La compatibilité de l’activité envisagée
        """;

    private static string CabinetRestrictionPage(string applicant, string minister) => $"""
        11. En conséquence, la Haute Autorité considère que le projet envisagé par {applicant} est compatible avec les
        fonctions publiques qu’elle a exercées, sous réserve qu’elle s’abstienne, dans le cadre de sa nouvelle activité
        professionnelle, de réaliser toute démarche, y compris de représentation d’intérêts, auprès :
        - de {minister}, tant que celle-ci sera membre du Gouvernement, et des personnes qui étaient membres de son
        cabinet en même temps qu’elle et qui occupent encore des fonctions publiques ; cette réserve vaut, pour chacune
        des personnes qu’elle vise, jusqu’à l’expiration d’un délai de trois ans suivant la cessation de la relation de
        travail entre {applicant} et la personne concernée ;
        - du service des réseaux.
        """;

    private static EthicsOpinionObservation CatalogueOpinion()
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/12/avis.pdf";
        var referenceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        var catalogue = new ObservationDocument("catalogue", "1", "HATVP", "Catalogue", EthicsConnector.CatalogueUrl,
            "Conditions HATVP", DateTimeOffset.UtcNow, null, "catalogue-sha256");
        return new EthicsOpinionObservation(new ObservationEvidence($"ethics:{Number}:{referenceHash}", "Tableau",
            "official_record", OpinionOn, [url], Document: catalogue), Number, OpinionOn,
            "Reconversion professionnelle (agent)", null, url);
    }
}
