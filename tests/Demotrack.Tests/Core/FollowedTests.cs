using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class FollowedTests
{
    private static readonly Dictionary<string, string> None = [];
    private static readonly DateOnly Day = new(2025, 1, 1);
    private static readonly HashSet<string> Following = ["rapports"];

    // Trois fiches : la première ne tient qu'aux rapports, la deuxième aux deux sources, la troisième au Journal officiel.
    [Fact]
    public void AReportCompletesACardAndNeverCreatesOne()
    {
        var (alone, shared, known, act) = (Mention("rapports"), Mention("rapports"), Mention("jorf"), Mention("jorf"));
        var (lost, common) = (Body(), Body());
        var inputs = new Inputs([alone, shared, known, act], [lost, common], [Held(alone, lost), Held(alone, common), Held(shared, common), Held(known, null)]);
        var matching = new Matching([[Of(alone)], [Of(shared), Of(known)], [Of(act)]], [new(0, 1, 0.5, "nom"), new(1, 2, 0.5, "nom")], 1);

        var (left, cards) = Followed.Only(inputs, matching, Following);

        Assert.Equal([shared.Id, known.Id, act.Id], cards.Cards.SelectMany(c => c.Select(m => m.Mention)));
        Assert.Equal([shared.Id, known.Id, act.Id], left.People.Select(p => p.Id));
        Assert.Equal([shared.Id, known.Id], left.Facts.Select(f => f.PersonId!.Value));
        // L'organisme cité par une personne suivie reste.
        Assert.Equal(common.Id, Assert.Single(left.Organizations).Id);
        // Le renvoi entre les deux fiches gardées suit leur nouveau rang.
        Assert.Equal(new Homonym(0, 1, 0.5, "nom"), Assert.Single(cards.Homonyms));
    }

    [Fact]
    public void TheAnnualReportsAreTheOnlySourceThatCreatesNoCard() =>
        Assert.Equal("rapports-annuels", Assert.Single(Registry.Sources, s => !s.CreatesPeople).Name);

    private static Person Mention(string source) => new(Guid.NewGuid(), source, "clé", "Alix FICTIF", "Alix", "FICTIF", null, null, null, [], None, Day, Day);
    private static Organization Body() => new(Guid.NewGuid(), "rapports", "clé", "Exemple SA", null, [], None);
    private static Member Of(Person person) => new(person.Id, true, null, []);
    private static Fact Held(Person person, Organization? body) =>
        new(Guid.NewGuid(), person.Source, "clé", "direction", person.Id, body?.Id, null, null, "administrateur", null, null, null, null, null, null, None, Day, Day);
}
