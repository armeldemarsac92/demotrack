using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpFormerReferralTests
{
    private const string Number = "2025-147";
    private static readonly DateOnly OpinionOn = new(2025, 6, 12);
    private const string Appointment = ", conseillère prospective, chargée des relations avec les associations extérieures et le monde économique " +
        "au sein de son cabinet lorsqu’il était ministre de la cohésion, du 1er août 2022 au 9 septembre 2024";

    [Fact]
    public void ReadsTheDatedAppointmentUnderTheEarlierPortfolio()
    {
        var page = Page("Le ministre des transports", Appointment + ". Elle occupait précédemment, à compter du 5 janvier 2021, " +
            "les fonctions de conseillère presse au sein du même cabinet");
        var subject = Assert.IsType<HatvpMobilitySubject>(HatvpMobilityOpinionConnector.Extract(page, Number, OpinionOn));
        var office = Assert.Single(subject.Offices);

        Assert.Equal("conseillère prospective, chargée des relations avec les associations extérieures et le monde économique", office.Title);
        Assert.Equal("cabinet du ministre de la cohésion", office.Organization);
        Assert.Equal("ministerial_cabinet", office.Kind);
        Assert.Equal("Page 1, paragraphe 1, phrase 1", office.Locator);
        Assert.Equal(new HatvpOfficeDate(new DateOnly(2022, 8, 1), "day", "1er août 2022"), office.StartsOn);
        Assert.Equal(new HatvpOfficeDate(new DateOnly(2024, 9, 9), "day", "9 septembre 2024"), office.EndsOn);
    }

    [Theory]
    [InlineData("La ministre des transports", "lorsqu’il", "lorsqu’il")]
    [InlineData("Le ministre des transports et la ministre de la justice", "lorsqu’il", "lorsqu’il")]
    [InlineData("Le ministre des transports", "de la cohésion,", "de la cohésion et de la ministre de la justice,")]
    [InlineData("Le ministre des transports", "de la cohésion,", "de la cohésion en déplacement à l’étranger,")]
    [InlineData("Le ministre des transports", "du 1er août 2022", "du 1er août")]
    [InlineData("Le ministre des transports", "au 9 septembre 2024", "au 9 septembre 2026")]
    [InlineData("Le ministre des transports", "et le monde économique", "et cheffe de pôle")]
    [InlineData("Le ministre des transports", "et le monde économique", "auprès du maire")]
    [InlineData("Le ministre des transports", "son cabinet lorsqu’il", "son « cabinet » lorsqu’il")]
    public void RequiresOneExplicitFormerAppointmentOfTheReferringMinister(string authority, string text, string replacement)
    {
        Assert.Null(HatvpMobilityOpinionConnector.Extract(Page(authority, Appointment.Replace(text, replacement, StringComparison.Ordinal)),
            Number, OpinionOn));
    }

    private static string Page(string authority, string apposition) => $"""
        Avis n° {Number} du 12 juin 2025
        relatif à la mobilité professionnelle de Madame Camille Lambert
        LE PRESIDENT DE LA HAUTE AUTORITE,
        Rend l’avis suivant :
        1. {authority} a saisi la Haute Autorité d’une demande d’avis sur la mobilité professionnelle de Madame Camille Lambert{apposition}.
        I. La saisine
        """;
}
