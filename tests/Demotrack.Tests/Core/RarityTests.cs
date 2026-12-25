using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extrait réel du répertoire, dates de naissance remplacées. Deux lignes ajoutées : un homonyme et un second mandat.
public sealed class RarityTests
{
    private static readonly Elected[] People = [.. Rne.People(new MemoryStream(Extrait.Bytes("rne.csv")))];

    [Fact]
    public void ANameIsCountedOncePerPersonNotPerMandate()
    {
        var rarity = new Rarity(People);
        Assert.Equal((8, 7), (People.Length, rarity.People));
        Assert.Equal(2.0 / 7, rarity.Of("chantal", "armando"), 9);
    }

    [Fact]
    public void AnAbsentNameStillHasAFrequency()
    {
        var rarity = new Rarity(People);
        // Prénom connu, patronyme inconnu, puis nom entièrement inconnu.
        Assert.Equal(2.0 / 7 * (0.5 / 7), rarity.Of("chantal", "inconnu"), 9);
        Assert.True(rarity.Of("personne", "inconnu") is > 0 and < 0.01);
        // Sans répertoire, un nom ne prouve rien.
        Assert.Equal(1, new Rarity([]).Of("chantal", "armando"));
    }

    [Fact]
    public void TheDirectoryIsAReferenceNeverPublished() =>
        Assert.All(new Rne().Read(new MemoryStream(Extrait.Bytes("rne.csv")), new("cm", "https://exemple.test", new(2026, 11, 20))),
            row => Assert.IsType<Rejection>(row));
}
