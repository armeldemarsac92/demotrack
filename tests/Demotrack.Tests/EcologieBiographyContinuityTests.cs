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

    [Fact]
    public void A_historical_acronym_requires_a_definition_in_its_own_edition()
    {
        const string expanded = "Agence maritime des marais";
        var former = EmployerProof("ancienne-cle", "AMM", 2);
        var current = EmployerProof("nouvelle-cle", expanded, 0) with { Acronym = "AMM" };
        var definition = AcronymProof("Agence maritime des marais (AMM) de Port-Fleuri", 2);

        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([current], [former, definition with { Revision = 1 }]));
        var matches = CanonicalBiographyObservations.MatchEcologieProofHistory([current], [former, definition]);
        Assert.Equal(former.TermKey, Assert.Single(matches[current.TermKey]).TermKey);
    }

    [Fact]
    public void A_key_used_with_two_expansions_cannot_transfer_an_older_withdrawal()
    {
        var first = EmployerProof("ancienne-cle", "AMM", 1);
        var next = first with { Revision = 2 };
        var current = EmployerProof("nouvelle-cle", "Agence maritime des marais", 0) with { Acronym = "AMM" };
        var prior = new[] { first, AcronymProof("Agence maritime des marais (AMM) de Port-Fleuri", 1),
            next, AcronymProof("Agence métropolitaine de mobilité (AMM)", 2) };

        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([current], prior));
    }

    [Fact]
    public void An_ambiguous_intermediate_edition_can_block_an_earlier_key_transfer()
    {
        var first = EmployerProof("ancienne-cle", "AMM", 1);
        var next = first with { Revision = 2 };
        var current = EmployerProof("nouvelle-cle", "Agence maritime des marais", 0) with { Acronym = "AMM" };
        var prior = new[] { first, AcronymProof("Agence maritime des marais (AMM)", 1), next,
            AcronymProof("Agence maritime des marais (AMM)", 2),
            AcronymProof("Agence métropolitaine de mobilité (AMM)", 2) with { Locator = "Parcours, élément 2" } };

        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([current], prior));
    }

    [Fact]
    public void A_local_workplace_keeps_the_older_withdrawal_scope_without_inheriting_the_parent_key()
    {
        var parent = EmployerProof("ancien-mandat", "Agence maritime des marais", 1);
        var local = EmployerProof("mandat-local", "Agence maritime des marais (AMM) de Port-Fleuri", 0);
        var later = local with { TermKey = "mandat-local-suivant", StartsAt = "2021" };

        Assert.Empty(CanonicalBiographyObservations.MatchEcologieProofHistory([local, later], [parent]));
        var withdrawals = CanonicalBiographyObservations.QualifiedEcologieRoleWithdrawals([local, later], [parent]);
        Assert.Equal([parent.OrganizationKey, parent.TermKey], Assert.Single(withdrawals).Value.Select(key => key.Key));

        var otherPlace = local with { OrganizationName = "Agence maritime des marais (AMM) de Belle-Rive", Revision = 2 };
        Assert.Empty(CanonicalBiographyObservations.QualifiedEcologieRoleWithdrawals([local], [parent, otherPlace]));
    }

    [Fact]
    public void A_role_attested_at_two_locations_retains_both_of_its_earlier_keys()
    {
        var first = EmployerProof("première-clé", "Agence maritime des marais", 1);
        var second = EmployerProof("deuxième-clé", "AMM", 1) with { Locator = "Parcours, élément 4" };
        var current = first with { TermKey = "nouvelle-cle", Acronym = "AMM", Revision = 0, Locator = $"{first.Locator}\n{second.Locator}" };

        var matches = CanonicalBiographyObservations.MatchEcologieProofHistory([current],
            [first, second, AcronymProof("Agence maritime des marais (AMM) de Port-Fleuri", 1)]);
        Assert.Equal(new[] { second.TermKey, first.TermKey }, matches[current.TermKey].Select(proof => proof.TermKey).Order(StringComparer.Ordinal));
    }

    private static CanonicalBiographyObservations.EcologieProof EmployerProof(string key, string organization, long revision) =>
        new("https://exemple.invalid/notice", "Parcours, élément 3", "notice", "Directrice", "2014", "2020", key,
            organization, organization, "Organisme", revision);

    private static CanonicalBiographyObservations.EcologieProof AcronymProof(string label, long revision) =>
        EmployerProof("observation-definition", label, revision) with { Locator = "Parcours, élément 1", Title = "Chargée de mission" };

    private static CanonicalBiographyObservations.EcologieProof Proof(string key, string locator, string organization, long revision) =>
        new("https://exemple.invalid/notice", locator, "notice", "Maire", "2014", "2020", key, organization, organization,
            "Collectivité territoriale", revision);
}
