using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class BiographyOrganizationLabelsTests
{
    [Theory]
    [InlineData("Agence d’Étude des Rivages (AER)", "Agence d’Étude des Rivages", "AER")]
    [InlineData("Agence des Rivages (AR) de Hautes-Rives", "Agence des Rivages", "AR")]
    [InlineData("Agence des Rivages (AR) d’Île-de-Rive", "Agence des Rivages", "AR")]
    public void ReadsTheNameAndAcronymPrintedTogether(string label, string name, string acronym)
    {
        Assert.Equal((name, acronym), BiographyOrganizationLabels.ReadExplicitAcronym(label));
    }

    [Theory]
    [InlineData("Agence des Rivages")]
    [InlineData("Agence des Rivages (Hautes-Rives)")]
    [InlineData("Agence des Rivages (HR)")]
    [InlineData("Agence des Rivages (Ar)")]
    [InlineData("Agence Œcuménique (AŒ)")]
    [InlineData("Agence des Rivages (AR) depuis 2020")]
    [InlineData("Agence des Rivages (AR) et Institut de la Rive")]
    [InlineData("Agence des Rivages et Institut Marin (ARIM)")]
    public void RejectsUnstatedAcronymsAndAmbiguousLabels(string label)
    {
        Assert.Null(BiographyOrganizationLabels.ReadExplicitAcronym(label));
    }
}
