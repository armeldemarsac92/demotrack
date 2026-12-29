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
    public void ANameSeenOnceIsRarerThanItsCount()
    {
        // Huit noms vus une fois, un seul vu deux fois : « vu une fois » vaut 2 × 1 / 8, pas 1.
        var rare = Enumerable.Range(0, 8).Select(i => Person($"Prénom{(char)('a' + i)}", $"Nom{(char)('a' + i)}", "1950-01-01"));
        var rarity = new Rarity([.. rare, Person("Anne", "Petit", "1961-01-01"), Person("Anne", "Petit", "1987-01-01")]);
        Assert.Equal(0.25 / 10, rarity.Of("prenoma", "noma"), 9);
        // Aucun nom n'est vu trois fois : rien ne corrige « vu deux fois ».
        Assert.Equal(2.0 / 10, rarity.Of("anne", "petit"), 9);
    }

    [Fact]
    public void AKnownNameIsNeverRarerThanItsTwoParts()
    {
        // Un prénom et un patronyme courants, réunis une seule fois : le hasard suffit à en faire d'autres.
        Elected[] common = [.. Enumerable.Range(0, 6).SelectMany(i => new[] { Person("Anne", $"Nom{(char)('a' + i)}", "1950-01-01"), Person($"Prénom{(char)('a' + i)}", "Petit", "1950-01-01") })];
        var rarity = new Rarity([.. common, Person("Anne", "Petit", "1950-01-01"), Person("Luc", "Roux", "1950-01-01"), Person("Luc", "Roux", "1960-01-01")]);
        Assert.Equal(7.0 / 15 * (7.0 / 15), rarity.Of("anne", "petit"), 9);
    }

    private static Elected Person(string given, string family, string birth) => new(given, family, "Mme", birth, []);

    [Fact]
    public void TheDirectoryIsAReferenceNeverPublished() =>
        Assert.All(new Rne().Read(new MemoryStream(Extrait.Bytes("rne.csv")), new("cm", "https://exemple.test", new(2026, 11, 20))),
            row => Assert.IsType<Rejection>(row));
}
