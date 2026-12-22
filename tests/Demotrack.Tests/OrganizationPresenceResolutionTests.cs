using Demotrack.Canonical;
using Demotrack.Canonical.Knowledge;
using Xunit;

namespace Demotrack.Tests;

public sealed class OrganizationPresenceResolutionTests
{
    [Fact]
    public void LesInscriptionsConcurrentesSevaluentSurTousLesSitesDuGroupe()
    {
        static OrganizationPresenceResolution.Entry Entry(int id, string site, string authority) =>
            new(Guid.NewGuid(), id, "site:" + site, "institut", site, "adresse", nameof(OrganizationExtent.Whole),
                id == 1 ? new[] { "siren:123456782" } : Array.Empty<string>(), false, "registre-" + id, 1,
                "fiche-" + id, new string((char)('a' + id), 64), $"https://registre.test/{id}")
            { Origin = new(authority, "inscription-" + id, true) };

        var first = Entry(1, "premier.test", "recueil");
        var second = first with { Site = "site:second.test", Homepage = "second.test" };
        var b = Entry(2, "premier.test", "annuaire");
        var c = Entry(3, "second.test", " ANNUAIRE ");
        var disputed = OrganizationPresenceResolution.Resolve([first, b, second, c], new IdentityDirections([]));
        Assert.Equal(2, disputed.Length);
        Assert.All(disputed, decision => Assert.Equal("ambiguous", decision.State));

        // A second potential representative for B does not settle the B/C rivalry.
        var third = b with { Site = "site:troisieme.test", Homepage = "troisieme.test" };
        var d = Entry(4, "troisieme.test", "quatrieme") with { Identifiers = new[] { "siren:732829320" } };
        var conflict = OrganizationPresenceResolution.Resolve([d, third, first, b, second, c], new IdentityDirections([]));
        Assert.Equal(3, conflict.Length);
        Assert.All(conflict, decision => Assert.Equal("ambiguous", decision.State));

        var independent = c with { Origin = new("troisieme", "fiche-3", true) };
        var compatible = OrganizationPresenceResolution.Resolve([independent, second, b, first], new IdentityDirections([]));
        Assert.Equal(2, compatible.Length);
        Assert.All(compatible, decision => Assert.Equal("confirmed", decision.State));

        var alreadyKnown = new IdentityDirections([(first.Id, b.Id), (first.Id, c.Id)]);
        var supporting = OrganizationPresenceResolution.Resolve([first, b, second, c], alreadyKnown);
        Assert.Equal(2, supporting.Length);
        Assert.All(supporting, decision => Assert.Equal("confirmed", decision.State));

        var sameFamily = new IdentityDirections([(b.Id, c.Id)]);
        var extended = OrganizationPresenceResolution.Resolve([first, b, second, c], sameFamily);
        var link = Assert.Single(extended, decision => decision.State == "confirmed");
        Assert.Equal((b.Id, first.Id), (link.ClaimantId, link.SubjectId));
    }
}
