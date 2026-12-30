using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AuditionsTests
{
    [Theory]
    [InlineData("Audition, ouverte à la presse, de Mme Anne Essai, directrice générale de l’Agence fictive du climat (AFC), sur le projet de loi de finances",
        "Mme|Anne|Essai|directrice générale de l’Agence fictive du climat|Agence fictive du climat|False")]
    [InlineData("Audition de M. Paul FICTIF, président de l’association Exemple, et de Mme Anne de L’Essai, secrétaire générale",
        "M.|Paul|FICTIF|président de l’association Exemple|association Exemple|False", "Mme|Anne|de L’Essai|secrétaire générale|association Exemple|True")]
    [InlineData("Audition de MM. Paul Fictif, secrétaire général, et Jean Essai, délégué national du Syndicat fictif des essais",
        "M.|Paul|Fictif|secrétaire général|Syndicat fictif des essais|True", "M.|Jean|Essai|délégué national du Syndicat fictif des essais|Syndicat fictif des essais|False")]
    [InlineData("Audition de Mme Anne Essai, directrice de la Banque fictive, de M. Paul Fictif, président, et Mme Luce Exemple, vice-présidente du Conseil fictif",
        "Mme|Anne|Essai|directrice de la Banque fictive|Banque fictive|False", "M.|Paul|Fictif|président|Conseil fictif|True", "Mme|Luce|Exemple|vice-présidente du Conseil fictif|Conseil fictif|False")]
    [InlineData("Audition de M. Paul Fictif, président du Conseil fictif ; Mme Anne Essai, cheffe de service",
        "M.|Paul|Fictif|président du Conseil fictif|Conseil fictif|False", "Mme|Anne|Essai|cheffe de service||True")]
    [InlineData("Audition du Groupe fictif des essais (GFE), représenté par Mme Anne Essai, présidente", "Mme|Anne|Essai|présidente|Groupe fictif des essais|False")]
    [InlineData("Audition de Mme Anne Essai et de M. Paul Fictif, membres de l’association Exemple",
        "Mme|Anne|Essai|membres de l’association Exemple|association Exemple|False", "M.|Paul|Fictif|membres de l’association Exemple|association Exemple|False")]
    [InlineData("Audition, à huis clos, de M. le général d’armée aérienne Paul Fictif, chef d’état-major de l’armée de l’air", "M.|Paul|Fictif|chef d’état-major de l’armée de l’air|état-major de l’armée de l’air|False")]
    [InlineData("Audition de Mme Anne Essai, garde des sceaux, ministre de la justice", "Mme|Anne|Essai|garde des sceaux, ministre de la justice||False")]
    [InlineData("Audition de M. Paul Fictif, directeur de la Banque fictive, conseiller auprès de Mme Anne Essai", "M.|Paul|Fictif|directeur de la Banque fictive, conseiller auprès|Banque fictive|False")]
    [InlineData("Entretien de Mme Anne Essai, présidente, avec M. Paul Fictif, directeur de la Banque fictive", "M.|Paul|Fictif|directeur de la Banque fictive|Banque fictive|False")]
    [InlineData("Fédération fictive (FF) – M. Paul Fictif, président", "M.|Paul|Fictif|président|Fédération fictive|False")]
    [InlineData("Examen de la proposition de loi de M. Paul Fictif visant à simplifier (n° 12) (Mme Anne Essai, rapporteure)")]
    [InlineData("Audition publique sur les essais (M. Paul Fictif, rapporteur)")]
    public void ReadsWhoIsHeardAndForWhom(string line, params string[] expected) => Assert.Equal(expected, Heard(line));

    [Fact]
    public void AListUnderATitleIsOneHearing()
    {
        string[] lines = [.. new[] { "Audition conjointe :", "- Centre fictif du livre :", "-- Mme Anne Essai, présidente.", "Syndicat fictifM. Paul Fictif, délégué général ;- M. Jean Exemple, trésorier", "Examen du rapport de M. Luc Autre" }.SelectMany(AuditionsAssemblee.Parts)];
        var hearing = Assert.Single(AuditionsAssemblee.Read(lines));
        Assert.Equal(["Essai|Centre fictif du livre", "Fictif|Syndicat fictif", "Exemple|Syndicat fictif"], hearing.People.Select(p => $"{p.Family}|{p.Organization}"));
    }

    [Fact]
    public void AHearingGivesTheOfficeOfThatDayAndTheOfficialMinutes()
    {
        var rows = Write("Audition de Mme Anne Essai, directrice de l’Agence fictive");
        var claim = Assert.Single(rows.OfType<Claim>());
        Assert.Equal(("fonction", "directrice de l’Agence fictive", "Agence fictive", "2026-12-14"), (claim.Kind, claim.Title, claim.Org!.Label, claim.Attributes["signé_le"]));
        Assert.Null(claim.Starts);
        Assert.Null(claim.Ends);
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/opendata/CR1.html", claim.Attributes["page"]);
        Assert.Equal([AuditionsAssemblee.Witness, AuditionsAssemblee.Represented], rows.OfType<Participation>().Select(p => p.Role));
    }

    [Fact]
    public void AMinisterSpeaksForTheirMinistry()
    {
        var organization = Assert.Single(Write("Audition de M. Paul Fictif, ministre de la justice").OfType<OrgMention>());
        Assert.Equal(("Ministère de la justice", "fonction"), (organization.Label, organization.Attributes[Organizations.Guessed]));
    }

    // La phrase continue après la fonction : la suite de l'ordre du jour, une heure, ou une autre personne (#822).
    [Theory]
    [InlineData(", ministre des comptes publics, sur :")]
    [InlineData(", ministre des comptes publics, et discussion générale")]
    [InlineData(", ministre des comptes publics, examen")]
    [InlineData(", ministre des comptes publics et examen et vote sur le projet")]
    [InlineData(", ministre des comptes publics :")]
    [InlineData(", ministre des comptes publics A 19 heures :")]
    [InlineData(", ministre des comptes publics 16h30:")]
    [InlineData(", ministre des comptes publics et Jean-Paul FICTIF, Haut-Commissaire chargé des essais")]
    [InlineData(", ministre des comptes publics, de Jacques FICTIF, ministre des essais")]
    [InlineData(", ministre des comptes publics, M. FICTIF, ministre des essais")]
    public void ATitleStopsWhereTheOfficeEnds(string rest) => Assert.Equal("ministre des comptes publics", AuditionsAssemblee.Stated(rest));

    [Theory]
    [InlineData("directeur des études, des examens et de la vie étudiante")]
    [InlineData("présidente de Bouygues Telecom, administratrice de Radio FRANCE, conseillère")]
    [InlineData("directeur de la recherche et des votes électroniques")]
    public void AnOfficeKeepsAllItsWords(string title) => Assert.Equal(title, AuditionsAssemblee.Stated(", " + title));

    [Theory]
    [InlineData("Audition de Mme Anne Essai, mère d’une victime")]
    [InlineData("Audition de Mme Anne Essai")]
    public void AVictimOrSomeoneWithoutOfficeIsNotNamed(string line) => Assert.Empty(Write(line));

    [Fact]
    public void AFormerOfficeIsNoOfficeOfThatDay()
    {
        var rows = Write("Audition de M. Paul Fictif, ancien directeur de l’Agence fictive");
        Assert.Single(rows.OfType<PersonMention>());
        Assert.Empty(rows.OfType<Claim>());
    }

    [Fact]
    public void ThePurposeOfTheHearingIsNotPartOfTheOffice()
    {
        var claim = Assert.Single(Write("Audition de M. Paul Fictif, ministre des Armées, pour un point sur le contexte international").OfType<Claim>());
        Assert.Equal(("ministre des Armées", "Ministère des Armées"), (claim.Title, claim.Org!.Label));
    }

    [Fact]
    public void AnOrganizationIsRepresentedEvenWithoutAnOffice()
    {
        var rows = Write("Fédération fictive – M. Paul Fictif");
        Assert.Equal("Fédération fictive", Assert.Single(rows.OfType<OrgMention>()).Label);
        Assert.Equal([AuditionsAssemblee.Witness, AuditionsAssemblee.Represented], rows.OfType<Participation>().Select(p => p.Role));
        Assert.Empty(rows.OfType<Claim>());
    }

    [Fact]
    public void ACorrectedTitleKeepsTheSameHearing() =>
        Assert.Equal(Key("Audition de Mme Anne Essai, directrice de l’Agence fictive"), Key("Audition de Mme Anne Essay, directrice de l’Agence fictive"));

    private static string Key(string line) => Assert.Single(Write(line).OfType<Activity>()).Key;

    private static string[] Heard(string line) =>
        [.. AuditionsAssemblee.Read([.. AuditionsAssemblee.Parts(line)]).SelectMany(h => h.People).Select(p => $"{p.Civility}|{p.Given}|{p.Family}|{p.Quality}|{p.Organization}|{p.Shared}")];

    private static Row[] Write(string line)
    {
        var meeting = new Activity("RU1", "RU1.json", line, ReunionsAssemblee.Kind, line) { Starts = SourceDate.Parse("2026-12-14"), Details = new Dictionary<string, string> { [ReunionsAssemblee.Minutes] = "CR1" } };
        return [.. AuditionsAssemblee.Write(meeting, [line], _ => null)];
    }
}
