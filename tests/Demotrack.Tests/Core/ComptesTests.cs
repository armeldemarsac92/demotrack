using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ComptesTests
{
    [Fact]
    public void ACompanyListsItsFinancialYearsAndMarksACancelledDeposit()
    {
        // Dix-neuf avis réels : l'un annule le dépôt de l'exercice 2022.
        var rows = Read(new ComptesSocietes(), "comptes-societes.json", "410770457");
        var years = rows.OfType<Activity>().ToArray();
        Assert.Equal(18, years.Length);
        Assert.Equal(2022, Assert.Single(years, y => y.Status == Activity.Cancelled).Starts!.Value!.Value.Year);
        // Le nom de chaque époque est gardé.
        Assert.Equal(["E.M.G. STORES", "EMG STORES"], years.Select(y => y.Title).Distinct().Order());
        Assert.StartsWith("https://www.bodacc.fr/", years[0].Details["page"]);
        var company = Assert.Single(rows.OfType<OrgMention>());
        Assert.Equal(("", "siren", "410770457"), (company.Label, Assert.Single(company.Identifiers).Authority, company.Identifiers[0].Value));
        Assert.Empty(Read(new ComptesSocietes(), "comptes-societes.json", "542107651"));
    }

    [Fact]
    public void ACorrectedDepositReplacesTheFirstAndAnUnknownAssociationIsLeftOut()
    {
        var rows = Read(new ComptesAssociations(), "comptes-associations.json", "dca", "392527727");
        var deposit = Assert.Single(rows.OfType<Activity>());
        Assert.Equal(("CRECHE PLUME ET BULLE", new DateOnly(2019, 12, 31)), (deposit.Title, deposit.Starts!.Value));
        Assert.EndsWith("392527727_31122019_rectif1", deposit.Details["page"]);
        Assert.Equal(deposit, Assert.Single(rows.OfType<Participation>()).Activity);
    }

    private static Row[] Read(Demotrack.Core.Collect.Source source, string file, string id, params string[] kept) =>
        [.. source.Read(new MemoryStream(Extrait.Bytes(file)), new(id, "", default) { Kept = kept.ToHashSet() })];
}
