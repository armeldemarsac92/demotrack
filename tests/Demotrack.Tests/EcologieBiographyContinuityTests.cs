using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class EcologieBiographyContinuityTests
{
    [Theory]
    [InlineData("Parcours, élément 3, proposition 1", "Parcours, élément 3", true, true)]
    [InlineData("Parcours, élément 3, proposition 1", "Parcours, élément 3", false, false)]
    [InlineData("Parcours, élément 3, proposition 1", "Parcours, élément 3, proposition 2", true, false)]
    public void An_older_element_locator_can_match_a_dated_clause(string current, string prior, bool isDated, bool expected)
    {
        Assert.Equal(expected, CanonicalBiographyObservations.ComparableEcologieLocation(current, prior, isDated));
    }

    [Fact]
    public void A_municipal_designation_keeps_its_geographic_qualifier()
    {
        var historical = CanonicalBiographyObservations.EcologieEmployerLabel("Maire", "Hautes-Rives", "Commune");
        var qualified = CanonicalBiographyObservations.EcologieEmployerLabel("Maire", "Hautes-Rives (Vallées)", "Collectivité territoriale");
        var other = CanonicalBiographyObservations.EcologieEmployerLabel("Maire", "Hautes-Rives (Estuaires)", "Collectivité territoriale");

        Assert.Equal(historical.Name, qualified.Name);
        Assert.Null(historical.Qualifier);
        Assert.NotEqual(qualified.Qualifier, other.Qualifier);
    }

    [Fact]
    public void A_departmental_councillor_represents_the_department_despite_a_canton_qualifier()
    {
        var historical = CanonicalBiographyObservations.EcologieEmployerLabel(
            "Conseillère départementale", "Département des Hautes-Rives", "Collectivité territoriale");
        var qualified = CanonicalBiographyObservations.EcologieEmployerLabel(
            "Conseillère départementale", "Hautes-Rives, canton des Estuaires", "Collectivité territoriale");
        var business = CanonicalBiographyObservations.EcologieEmployerLabel(
            "Directrice", "Hautes-Rives, canton des Estuaires", "Entreprise");

        Assert.Equal(historical, qualified);
        Assert.NotEqual(historical.Name, business.Name);
    }

    [Theory]
    [InlineData("Parcours, élément 3, proposition 1", "Parcours, élément 3, proposition 1", "Hautes-Rives (Vallées)", "Hautes-Rives (Estuaires)")]
    [InlineData("Parcours, élément 3, proposition 1", "Parcours, élément 3, proposition 2", "Hautes-Rives", "Hautes-Rives")]
    public void A_less_precise_edition_cannot_transfer_the_older_withdrawal_key_to_a_conflicting_proof(
        string formerLocator, string currentLocator, string formerName, string currentName)
    {
        var first = Proof("ancien-mandat", "Parcours, élément 3", "Hautes-Rives", 1);
        var next = Proof("ancien-mandat", formerLocator, formerName, 2);
        var lessPrecise = first with { Revision = 3 };
        var current = Proof("nouvelle-observation", currentLocator, currentName, 0);

        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([current], [first, next, lessPrecise]));
    }

    [Fact]
    public void Two_clauses_of_the_same_element_can_each_have_an_exact_earlier_proof()
    {
        var first = Proof("premier-mandat", "Parcours, élément 3, proposition 1", "Hautes-Rives (Vallées)", 1);
        var second = Proof("deuxième-mandat", "Parcours, élément 3, proposition 2", "Hautes-Rives (Estuaires)", 1);
        var current = new[] { first with { TermKey = "observation-1", Revision = 0 }, second with { TermKey = "observation-2", Revision = 0 } };

        var matches = CanonicalBiographyObservations.MatchEcologieProofHistory(current, [first, second]);
        Assert.Equal(first.TermKey, Assert.Single(matches["observation-1"]).TermKey);
        Assert.Equal(second.TermKey, Assert.Single(matches["observation-2"]).TermKey);

        var legacyElement = Proof("mandat-indéterminé", "Parcours, élément 3", "Hautes-Rives", 1);
        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory(current, [legacyElement]));
        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([legacyElement],
            [first, second with { Revision = 2 }]));
    }

    private static CanonicalBiographyObservations.EcologieProof Proof(string key, string locator, string organization, long revision) =>
        new("https://exemple.invalid/notice", locator, "notice", "Maire", "2014", "2020", key, organization, organization,
            "Collectivité territoriale", revision);
}
