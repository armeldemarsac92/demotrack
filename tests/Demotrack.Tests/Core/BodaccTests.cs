using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class BodaccTests
{
    private const string Siren = "388286056";
    private static readonly Guid Person = Guid.NewGuid(), Company = Guid.NewGuid();
    private static readonly Row[] Rows = [.. new Bodacc().Read(new MemoryStream(Extrait.Bytes("bodacc.json")), new(Siren, "", default))];

    // Trois annonces réelles. Celle de 2017 est mal encodée par la source.
    [Fact]
    public void ANoticeNeverMentionsAPerson()
    {
        Assert.Equal(2, Rows.OfType<Claim>().Count());
        Assert.Equal("texte mal encodé par la source", Assert.Single(Rows.OfType<Rejection>()).Reason);
        Assert.Empty(Rows.OfType<PersonMention>());
        Assert.All(Rows.OfType<Claim>(), c => Assert.Null(c.Person));
    }

    [Fact]
    public void ADeclaredMandateIsConfirmedByTheFirstAndLastNotices()
    {
        var episode = Confirm("Pierre", "BIHL", null, null);
        Assert.Equal(["CONSEIL GENERAL DU HAUT-RHIN représenté par BIHL (Pierre)", "CONSEIL DEPARTEMENTAL DU HAUT-RHIN (AFJ) représenté par BIHL Pierre"],
            episode.Proofs.Select(p => p.Fact.Excerpt[p.Fact.Excerpt.IndexOf("CONSEIL ", StringComparison.Ordinal)..]).ToArray());
        Assert.All(episode.Proofs, p => Assert.StartsWith("https://", p.Fact.Attributes["page"], StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Jean", "DIRINGER", null, null)]        // L'annonce cite Jean-Paul.
    [InlineData("Paul", "BIHL", null, null)]            // Un autre prénom.
    [InlineData("Pierre", "BIHL", null, 2010)]          // Mandat fini depuis longtemps.
    [InlineData("Pierre", "BIHL", 2025, null)]          // Mandat pas encore commencé.
    public void ANamesakeOrAnotherPeriodConfirmsNothing(string given, string family, int? start, int? end) => Assert.Empty(Confirm(given, family, start, end).Proofs);

    [Fact]
    public void AnotherCompanyConfirmsNothing() => Assert.Empty(Confirm("Pierre", "BIHL", null, null, "111111118").Proofs);

    private static Episode Confirm(string given, string family, int? start, int? end, string siren = Siren)
    {
        var episode = new Episode(Guid.NewGuid(), Person, Company, null, "direction", "Administrateur", Year(start), Year(end), default, default, true, []);
        var facts = Rows.OfType<Claim>().Select(c => new Fact(Guid.NewGuid(), "bodacc", c.Key, c.Kind, null, null, null, null, null, null, null, null, null, null, null,
            c.Attributes, default, default) { Excerpt = c.Excerpt });
        return Assert.Single(Notices.Confirm([episode], facts, _ => siren, _ => [(given, family)]));
    }

    private static When? Year(int? year) => year is { } y ? new(null, new(y, 1, 1), "year") : null;
}
