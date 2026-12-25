using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extraits du Répertoire national des associations du 1er octobre 2026, sans les adresses.
public sealed class AssociationsTests
{
    private static readonly Overrides None = new([], []);

    [Fact]
    public void ACitedAssociationHasItsNumberAndItsDates()
    {
        var found = Assert.Single(Read("waldec", "Association Anjorrant"));
        Assert.Equal(new Identifier("rna", "W442009252"), Assert.Single(found.Identifiers));
        Assert.Equal(("1971-09-07", "2022-10-10", "44"), (found.Attributes[Associations.Created], found.Attributes[Organizations.Closed], found.Attributes["departement"]));
        Assert.Empty(Read("waldec", "Association Exemple"));
    }

    [Fact]
    public void AShortTitleProvesNothing() => Assert.Empty(Read("waldec", "ADAC 37"));

    // L'ancien numéro, remplacé en 2009, n'est pas une autre association.
    [Fact]
    public void AReplacedNumberIsLeftOut() => Assert.Empty(Read("import", "Stade minervois - X I I I"));

    [Fact]
    public void OnlyANameUnknownToSireneIsLookedUpHere()
    {
        var association = Mention(Read("waldec", "Association Anjorrant")[0]);
        var cited = new Organization(Guid.NewGuid(), "source", "1", "Association Anjorrant", null, [], new Dictionary<string, string>()) { Held = new(2015, 1, 1) };
        Assert.True(Assert.Single(Organizations.Build([cited, association], None)).Identified);
        // SIRENE connaît ce nom : le répertoire des associations ne prend pas sa place, même si l'organisme de SIRENE est écarté.
        var known = association with { Id = Guid.NewGuid(), Identifiers = [new("siren", "111111118")], Attributes = new Dictionary<string, string>(association.Attributes) { [Organizations.Closed] = "2010-01-01" } };
        Assert.False(Assert.Single(Organizations.Build([cited, association, known], None)).Identified);
    }

    private static Organization Mention(OrgMention m) => new(Guid.NewGuid(), "associations", m.Key, m.Label, m.Kind, [.. m.Identifiers.Select(i => new MentionIdentifier(i.Authority, i.Value))], m.Attributes);

    private static OrgMention[] Read(string file, params string[] kept) =>
        [.. new Associations().Read(new MemoryStream(Extrait.Bytes($"associations-{file}.zip")), new Edition(file, "", default) { Kept = kept.ToHashSet() }).Cast<OrgMention>()];
}
