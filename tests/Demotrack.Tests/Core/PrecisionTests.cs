using System.Text.Json;
using Demotrack.Core.Build;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class PrecisionTests
{
    private static Elected Person(string family, string birth, params string[] places) => new("Anne", family, "Mme", birth, places);

    [Fact]
    public void TheMeasureComparesTheCardsWithTheHiddenBirths()
    {
        // Même commune : réunies. DURAND à raison, PETIT à tort. BLANC, sans commune partagée, reste sur deux fiches.
        Elected[] population =
        [
            Person("DURAND", "1950-01-01", "commune 1"), Person("DURAND", "1950-01-01", "commune 1"),
            Person("PETIT", "1961-01-01", "commune 2"), Person("PETIT", "1987-01-01", "commune 2"),
            Person("BLANC", "1972-01-01", "commune 3"), Person("BLANC", "1972-01-01", "commune 4")
        ];
        var measured = Precision.Measure(population, new Rarity(population))!;
        Assert.Equal((0.5, 0.5, 2L), (measured.Value, measured.Recall, measured.JoinedPairs));
        var mistake = Assert.Single(measured.Worst);
        Assert.Equal(("Anne PETIT", "commune 2"), (mistake.Name, mistake.FirstPlace));
        Assert.Contains("même organisme", mistake.Reason, StringComparison.Ordinal);
        // La naissance ne sort jamais du calcul.
        Assert.DoesNotMatch("19(50|61|72|87)", JsonSerializer.Serialize(measured));
    }

    [Fact]
    public void WithoutTheDirectoryNothingIsMeasured() => Assert.Null(Precision.Measure([], new Rarity([])));
}
