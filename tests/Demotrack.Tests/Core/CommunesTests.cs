using System.Text;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class CommunesTests
{
    private static readonly Overrides None = new([], []);

    // 32 communes citées dans des déclarations HATVP, dont le nom est porté par plusieurs communes. Sans code attendu : rien ne permet de trancher.
    [Fact]
    public void TownsOfTheSameNameAreToldApart()
    {
        var registry = Registry();
        var cases = Encoding.UTF8.GetString(Extrait.Bytes("communes-homonymes.csv")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(';')).ToArray();
        Assert.True(cases.Length >= 30);
        Assert.Empty(cases.Select(c =>
        {
            var card = Assert.Single(Organizations.Build([Cited(c[0], c[1], c[2]), .. registry], None));
            var found = card.Members.SelectMany(m => m.Mention.Identifiers).Where(i => i.Authority == "insee:COMM").Select(i => i.Value).Distinct().ToArray();
            var fine = c[3] == "" ? found.Length == 0 && card is { Siren: null, Ambiguous: true } : found is [var code] && code == c[3] && card.Siren is not null;
            return fine ? null : $"{string.Join(';', c)} → {string.Join(',', found)} {card.Siren}";
        }).OfType<string>());
    }

    [Fact]
    public void TwoTownsOfTheSameNameInTwoDepartmentsAreTwoCards() =>
        Assert.Equal(2, Organizations.Build([Cited("Mairie de Saint-Ouen", "departement", "41"), Cited("Commune de Saint-Ouen", "departement", "41"), Cited("Commune de Saint-Ouen", "", ""), .. Registry()], None).Length);

    [Fact]
    public void ATownWhoseSourcesDisagreeHasNoNumber()
    {
        var registry = Registry().Select(m => m.Attributes["departement"] == "41" && m.Identifiers.Length == 2
            ? m with { Attributes = new Dictionary<string, string>(m.Attributes) { [Organizations.Asked] = "commune autre nom" } } : m).ToArray();
        Assert.Null(Assert.Single(Organizations.Build([Cited("Commune de Saint-Ouen", "departement", "41"), .. registry], None)).Siren);
    }

    // Le code que la HATVP donne à Paris n'existe pas à l'Insee.
    [Fact]
    public void AnUnknownCodeIsReplacedByTheTownOfThatName()
    {
        var paris = Cited("Commune Paris (75)", "", "") with { Identifiers = [new("insee:COMM", "75000")] };
        Assert.Equal("217500016", Assert.Single(Organizations.Build([paris, .. Registry()], None)).Siren);
    }

    private static Organization Cited(string label, string territory, string value) =>
        new(Guid.NewGuid(), "source", Guid.NewGuid().ToString(), label, null, [], territory == "" ? new Dictionary<string, string>() : new() { [territory] = value });

    private static Organization[] Registry() => [.. new[] { "cog", "dgcl" }.SelectMany(file =>
        new Communes().Read(new MemoryStream(Extrait.Bytes($"communes-{file}.csv")), new(file, "", default)).Cast<OrgMention>()
            .Select(m => new Organization(Guid.NewGuid(), "communes", m.Key, m.Label, m.Kind, [.. m.Identifiers.Select(i => new MentionIdentifier(i.Authority, i.Value))], m.Attributes)))];
}
