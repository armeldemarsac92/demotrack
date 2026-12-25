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

    [Fact]
    public void AMergedTownKeepsEachTownItReplaces()
    {
        var merger = Read("mouvements").OfType<Claim>().Where(c => c.Starts!.Raw == "2023-01-01").ToArray();
        Assert.Equal(["Commune de Berzy-le-Sec (02)", "Commune de Noyant-et-Aconin (02)"], merger.Select(c => c.OtherOrg!.Label));
        Assert.All(merger, c => Assert.Equal(("succession", "Commune de Bernoy-le-Château (02)"), (c.Kind, c.Org!.Label)));
        // Noyant-et-Aconin a cédé son numéro à la commune nouvelle : elle garde sa propre fiche.
        Assert.Equal([new("insee:COMM", "02077")], merger[0].OtherOrg!.Identifiers);
        Assert.Equal([new("insee:commune-avant-fusion", "02564/2023-01-01")], merger[1].OtherOrg!.Identifiers);
    }

    [Fact]
    public void ATownBelongsToItsGrouping()
    {
        var link = Read("perimetres").OfType<Claim>().First();
        Assert.Equal(("Communauté d'agglomération GrandSoissons Agglomération", "240200477", "rattachement"), (link.OtherOrg!.Label, link.OtherOrg.Identifiers[0].Value, link.Kind));
        // Une commune que personne ne cite n'a pas de fiche.
        Assert.True(link.Org!.Attributes.ContainsKey(Organizations.Asked));
    }

    [Fact]
    public void AnOfficialCodeProvesTheSirenOfTheTown()
    {
        // Le nom désigne déjà la commune. Son code, donné par une source, en fait une certitude.
        var town = Registry().First(m => m.Identifiers.Length == 2);
        var cited = Cited($"Commune {town.Label} ({town.Attributes["departement"]})", "", "") with { Identifiers = [town.Identifiers[0]] };
        var member = Assert.Single(Organizations.Build([cited, .. Registry()], None)).Members.Single(m => m.Mention.Identifiers.Length == 2);
        Assert.StartsWith("même identifiant officiel", Assert.Single(member.Reasons), StringComparison.Ordinal);
    }

    private static Row[] Read(string file) => [.. new Communes().Read(new MemoryStream(Extrait.Bytes($"communes-{file}.csv")), new(file, "", default))];

    private static Organization Cited(string label, string territory, string value) =>
        new(Guid.NewGuid(), "source", Guid.NewGuid().ToString(), label, null, [], territory == "" ? new Dictionary<string, string>() : new() { [territory] = value });

    private static Organization[] Registry() => [.. new[] { "cog", "dgcl" }.SelectMany(file =>
        new Communes().Read(new MemoryStream(Extrait.Bytes($"communes-{file}.csv")), new(file, "", default)).Cast<OrgMention>()
            .Select(m => new Organization(Guid.NewGuid(), "communes", m.Key, m.Label, m.Kind, [.. m.Identifiers.Select(i => new MentionIdentifier(i.Authority, i.Value))], m.Attributes)))];
}
