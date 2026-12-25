using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class GroupsTests
{
    private static readonly Overrides None = new([], []);
    private static int next;

    private static Candidate Mention(string given = "Anne", string family = "MARTIN", string? birth = null, string[]? acts = null, int? year = null,
        string? record = null, params (string Authority, string Value)[] ids) => new(new Guid(Interlocked.Increment(ref next), 0, 0, new byte[8]))
    {
        Name = Names.Read(given, family), Birth = birth is null ? null : DateOnly.Parse(birth), Acts = acts ?? [], Record = record,
        FirstYear = year, LastYear = year, Identifiers = [.. ids.Select(i => new MentionIdentifier(i.Authority, i.Value))]
    };

    private static int[][] Cards(Overrides overrides, params Candidate[] mentions) => [.. new Groups(mentions, overrides).All().Select(g => g.ToArray())];

    [Fact]
    public void TheSameOfficialIdentifierOrRecordIsTheSamePerson()
    {
        Assert.Equal([[0, 1, 2]], Cards(None, Mention(ids: ("a", "1")), Mention("Annie", "DURAND", record: "r", ids: ("a", "1")), Mention(record: "r")));
        // Le même numéro chez une autre autorité ne prouve rien.
        Assert.Equal([[0], [1]], Cards(None, Mention(ids: ("a", "1")), Mention(ids: ("b", "1"))));
    }

    [Fact]
    public void TheSameNameInTheCitedActIsTheSamePerson()
    {
        var cards = Cards(None, Mention(acts: ["JORFTEXT1", "JORFTEXT2"]), Mention("anne", "de Martin", acts: ["JORFTEXT2"]),
            Mention("Paul", acts: ["JORFTEXT2"]), Mention(acts: ["JORFTEXT3"]));
        Assert.Equal([[0, 1], [2], [3]], cards);
    }

    [Fact]
    public void AGroupNeverHoldsTwoIdentifiersOfOneAuthority()
    {
        // Le troisième relie les deux premiers par l'acte cité, mais ils ont deux matricules.
        var mentions = new[] { Mention(ids: ("a", "1")), Mention(ids: ("a", "2")), Mention(acts: ["T"], ids: ("b", "1")), Mention(acts: ["T"], ids: [("a", "1"), ("b", "1")]) };
        Assert.Equal([[0, 2, 3], [1]], Cards(None, mentions));
        Assert.Equal([[0], [1]], Cards(new([(mentions[0].Id, mentions[1].Id)], []), mentions[0], mentions[1]));
    }

    [Fact]
    public void HomonymsBornOnDifferentDaysAreNeverJoined()
    {
        var (first, second, unknown) = (Mention(birth: "1960-01-01", acts: ["T"]), Mention(birth: "1980-05-05", acts: ["T"]), Mention(acts: ["T"]));
        Assert.Equal(2, Cards(None, first, second, unknown).Length);
        Assert.True(new Groups([first, second], None).Forbidden(0, 1));
        Assert.False(new Groups([first, unknown], None).Forbidden(0, 1));
    }

    [Fact]
    public void AManualDecisionComesFirst()
    {
        var (first, second, third) = (Mention(ids: ("a", "1")), Mention(ids: ("a", "1")), Mention(ids: ("a", "1")));
        // Séparées à la main, elles ne se rejoignent pas par un tiers.
        Assert.Equal(2, Cards(new([], [(first.Id, second.Id)]), first, second, third).Length);
        // Réunies à la main malgré une naissance mal saisie.
        var (one, other) = (Mention(birth: "1960-01-01"), Mention(birth: "1960-10-01"));
        Assert.Equal([[0, 1]], Cards(new([(one.Id, other.Id)], []), one, other));
    }

    [Fact]
    public void SixtyYearsApartNeedsACertainLink()
    {
        var groups = new Groups([Mention(year: 1950), Mention(year: 2011), Mention(year: 2010)], None);
        Assert.True(groups.Forbidden(0, 1));
        Assert.False(groups.Forbidden(0, 1, certain: true));
        Assert.False(groups.Forbidden(0, 2));
    }
}
