using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpCabinetChiefPeriodsTests
{
    private const string Number = "2025-147";
    private const string EarlierOffice = ", qui a exercé, du 4 mai 2022 au 2 août 2022, les fonctions de conseillère presse " +
        "au sein du cabinet de la ministre de la culture";
    private const string FirstCabinet = "cabinet de Madame Iris Valcourt, alors ministre de la culture";
    private const string SecondCabinet = "cabinet de Madame Iris Valcourt, alors ministre de la justice";
    private const string SecondPeriod = "du 19 mars 2024 au 5 juin 2025";
    private const string FirstSentence = "Page 1, paragraphe 1, phrase 1";
    private const string SecondSentence = "Page 1, paragraphe 1, phrase 2";
    private static readonly DateOnly OpinionOn = new(2025, 6, 12);

    [Fact]
    public void SeparatesSuccessiveChiefAppointmentsInTheSameCabinet()
    {
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + ". " + SameCabinetAppointments("7 mars 2024"))).Offices;

        Assert.Collection(offices,
            earlier => Assert.Equal("conseillère presse au sein du cabinet de la ministre de la culture", earlier.Title),
            first => AssertOffice(first, "cheffe du cabinet", FirstCabinet, new(2022, 8, 12), new(2024, 3, 7),
                $"{SecondSentence}, proposition 1"),
            second => AssertOffice(second, "cheffe du cabinet, chargée des relations avec les élus", FirstCabinet,
                new(2024, 3, 19), new(2025, 6, 5), $"{SecondSentence}, propositions 1 et 2"));

        var composite = Assert.IsType<HatvpFormerOffice>(offices[1].SupersededComposite);
        Assert.Same(composite, offices[2].SupersededComposite);
        var previousOrganization = $"{FirstCabinet} puis, {SecondPeriod}, celui de cheffe du même cabinet, chargée des relations avec les élus";
        Assert.Equal(previousOrganization, composite.Organization);
        Assert.Equal($"cheffe du {previousOrganization}", composite.Title);
        Assert.Equal((offices[1].StartsOn, offices[1].EndsOn), (composite.StartsOn, composite.EndsOn));
    }

    [Fact]
    public void ReadsThePortfoliosOfTwoNamedAppointmentsForTheContinuingApplicant()
    {
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + ". " + NamedAppointments())).Offices;

        Assert.Collection(offices,
            earlier => Assert.Equal("conseillère presse au sein du cabinet de la ministre de la culture", earlier.Title),
            first => AssertOffice(first, "cheffe de cabinet", FirstCabinet, new(2022, 8, 12), new(2024, 3, 7),
                $"{SecondSentence}, proposition 1 ; {FirstSentence}"),
            second => AssertOffice(second, "cheffe de cabinet", SecondCabinet, new(2024, 3, 19), new(2025, 6, 5),
                $"{SecondSentence}, proposition 2 ; {FirstSentence}"));
    }

    [Fact]
    public void RejectsOverlappingAppointmentsWithoutKeepingTheComposite()
    {
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + ". " + SameCabinetAppointments("27 mars 2024"))).Offices;

        Assert.Equal("conseillère presse au sein du cabinet de la ministre de la culture", Assert.Single(offices).Title);
    }

    [Theory]
    [InlineData(". Madame Rose Livernat a ensuite présenté le bilan du ministère")]
    [InlineData(" et celle-ci a annoncé sa démission")]
    public void RequiresImmediateContinuityBeforeFollowingThePronoun(string changeOfSubject)
    {
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + changeOfSubject + ". " + NamedAppointments())).Offices;

        Assert.StartsWith("conseillère presse au sein du cabinet de la ministre de la culture", Assert.Single(offices).Title);
    }

    [Theory]
    [InlineData("du 19 au 25 mars 2024")]
    [InlineData("à compter du 19 mars 2024")]
    public void DoesNotIncludeAnUnparsedSuccessorInTheFirstOffice(string successor)
    {
        var appointments = SameCabinetAppointments("7 mars 2024").Replace(SecondPeriod, successor, StringComparison.Ordinal);
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + ". " + appointments)).Offices;

        Assert.Single(offices);
    }

    [Fact]
    public void RejectsANegatedPortfolio()
    {
        var appointments = NamedAppointments().Replace("devenue ministre de la culture",
            "devenue ministre de la culture et non de la justice", StringComparison.Ordinal);
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(EarlierOffice + ". " + appointments)).Offices;

        Assert.Single(offices);
    }

    [Fact]
    public void LeadsTheReaderBackToTheFullMinisterNameForAnAbbreviatedCabinet()
    {
        var firstSentence = EarlierOffice.Replace("cabinet de la ministre de la culture", FirstCabinet, StringComparison.Ordinal);
        var earlierAppointments = SameCabinetAppointments("7 mars 2024")
            .Replace("Madame Iris Valcourt", "Madame Valcourt", StringComparison.Ordinal);
        var subject = Assert.IsType<HatvpMobilitySubject>(Extract(firstSentence + ". " + earlierAppointments));

        Assert.All(subject.Offices.Skip(1), office =>
        {
            Assert.Equal(FirstCabinet, office.Organization);
            Assert.EndsWith($" ; {FirstSentence}", office.Locator);
        });
        Assert.Equal(3, subject.Offices.Length);
    }

    [Fact]
    public void KeepsAnAbbreviatedMinisterWhenTheParagraphNamesAnotherPersonWithThatSurname()
    {
        var firstSentence = EarlierOffice.Replace("cabinet de la ministre de la culture", FirstCabinet, StringComparison.Ordinal);
        var appointments = NamedAppointments()
            .Replace("Madame Iris Valcourt, devenue", "Madame Valcourt, devenue", StringComparison.Ordinal)
            .Replace("Madame Iris Valcourt, alors", "Madame Louise Valcourt, alors", StringComparison.Ordinal);
        var offices = Assert.IsType<HatvpMobilitySubject>(Extract(firstSentence + ". " + appointments)).Offices;

        Assert.Equal(3, offices.Length);
        Assert.Equal("cabinet de Madame Valcourt, alors ministre de la culture", offices[1].Organization);
        Assert.Equal("cabinet de Madame Louise Valcourt, alors ministre de la justice", offices[2].Organization);
    }

    private static string SameCabinetAppointments(string firstEnd) =>
        $"Précédemment, du 12 août 2022 au {firstEnd}, l’intéressée a occupé le poste de cheffe du {FirstCabinet} " +
        $"puis, {SecondPeriod}, celui de cheffe du même cabinet, chargée des relations avec les élus";

    private static string NamedAppointments() =>
        "Du 12 août 2022 au 7 mars 2024, elle a occupé le poste de cheffe de cabinet de Madame Iris Valcourt, " +
        $"devenue ministre de la culture, puis, {SecondPeriod}, celui de cheffe de {SecondCabinet}";

    private static HatvpMobilitySubject? Extract(string introduction) => HatvpMobilityOpinionConnector.Extract($"""
        Avis n° {Number} du 12 juin 2025
        relatif à la mobilité professionnelle de Madame Alice Sorbier
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. La ministre de la culture a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de
        Madame Alice Sorbier{introduction}.
        I. La saisine
        """, Number, OpinionOn);

    private static void AssertOffice(HatvpFormerOffice office, string title, string cabinet, DateOnly start, DateOnly end, string locator)
    {
        Assert.Equal(title, office.Title);
        Assert.Equal(cabinet, office.Organization);
        Assert.Equal("ministerial_cabinet", office.Kind);
        Assert.Equal((start, "day"), (office.StartsOn!.Value, office.StartsOn.Precision));
        Assert.Equal((end, "day"), (office.EndsOn!.Value, office.EndsOn.Precision));
        Assert.Equal(locator, office.Locator);
    }
}
