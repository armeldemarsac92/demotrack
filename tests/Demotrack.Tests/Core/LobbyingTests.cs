using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class LobbyingTests
{
    private static readonly Row[] Rows = [.. new Lobbying().Read(new MemoryStream(Extrait.Bytes("lobbying.json")), new("repertoire", "https://exemple.test", new(2026, 12, 25)))];
    private static Activity Sheet(string id) => Rows.OfType<Activity>().Single(a => a.Key == id);
    private static (string Role, string Label, Identifier[] Identifiers)[] Parties(string id) =>
        [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == id).Select(p => (p.Role, p.Org!.Label, p.Org.Identifiers.ToArray()))];

    [Fact]
    public void AClientIsLinkedByItsNationalNumber()
    {
        var sheet = Rows.OfType<Participation>().First(p => p.Role == Lobbying.Client && p.Org!.Label == "ENGIE").Activity;
        var client = Assert.Single(Parties(sheet.Key), p => p.Label == "ENGIE");
        Assert.Equal([new Identifier("siren", "542107651")], client.Identifiers);
        Assert.Equal("FRANCE GAZ", Assert.Single(Parties(sheet.Key), p => p.Role == Lobbying.Declarant).Label);
    }

    // « (en propre) » : l'organisme agit pour lui-même, il n'est pas son propre client.
    [Fact]
    public void AnActionForOneselfHasNoClient()
    {
        var sheet = Sheet("2VRN5REH");
        Assert.Equal((Lobbying.Declarant, "ENGIE"), Assert.Single(Parties(sheet.Key).Select(p => (p.Role, p.Label))));
        Assert.Equal(("oui", "01-01-2025", "31-12-2025"), (sheet.Details["en_propre"], sheet.Starts!.Raw, sheet.Ends!.Raw));
    }

    // Les moyens sont déclarés par exercice, à part des actions : l'exercice 2023 d'Engie n'a ici aucune fiche.
    [Fact]
    public void EachExerciseKeepsItsSpendingRangeAndItsStaff()
    {
        var means = Rows.OfType<Participation>().Where(p => p.Role == Lobbying.Spender && p.Org!.Label == "ENGIE").Select(p => p.Activity).ToArray();
        Assert.Equal([("01-01-2023", "> = 1 250 000 euros et < 1 500 000 euros", "7.0"), ("01-01-2024", "> = 2 250 000 euros et < 2 500 000 euros", "3.52"), ("01-01-2025", "> = 2 250 000 euros et < 2 500 000 euros", "3.56")],
            means.Select(a => (a.Starts!.Raw, a.Details["dépenses"], a.Details["effectif"])).Order());
        Assert.All(means, a => Assert.Equal(Lobbying.Means, a.Kind));
    }

    // Le répertoire ne liste plus ce client : seul son nom est connu.
    [Fact]
    public void AClientNoLongerListedIsKnownByItsName() =>
        Assert.Empty(Assert.Single(Parties("EHLQ7LB3"), p => p.Role == Lobbying.Client && p.Label == "FEDERATION FRANCAISE DU BATIMENT").Identifiers);

    [Fact]
    public void ATargetedCategoryIsNeverAPersonNorAnOrganization()
    {
        Assert.Contains("Titulaire d'un emploi à la décision du Gouvernement", Sheet("EHLQ7LB3").Details["catégories_visées"].Split(Lobbying.Separator));
        Assert.All(Rows.OfType<Participation>(), p => Assert.Null(p.Person));
        Assert.DoesNotContain(Rows.OfType<OrgMention>(), o => o.Label.Contains("emploi à la décision", StringComparison.Ordinal) || o.Label.StartsWith("Député", StringComparison.Ordinal));
        Assert.DoesNotContain(Rows.OfType<PersonMention>(), p => p.RawName.Contains("Député", StringComparison.Ordinal));
    }

    // La même personne dirige et représente : une mention, deux fonctions.
    [Fact]
    public void APersonNamedTwiceByADeclarantIsOne()
    {
        var person = Assert.Single(Rows.OfType<PersonMention>(), p => p.FamilyName == "PARROT");
        Assert.Equal(["Représentant d’intérêts", "SG"], Rows.OfType<Claim>().Where(c => c.Person!.Key == person.Key).Select(c => c.Title!).Order());
    }

    [Fact]
    public void ANameRestoredByTheHatvpReplacesTheAbbreviation() =>
        Assert.Contains(Rows.OfType<OrgMention>(), o => o.Label == "FEDERATION DU BATIMENT ET DES TRAVAUX PUBLICS DE LA CHARENTE MARITIME");
}
