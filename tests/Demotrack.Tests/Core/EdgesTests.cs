using Dapper;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class EdgesTests
{
    private static readonly Guid Alix = Guid.NewGuid(), Sam = Guid.NewGuid(), Parent = Guid.NewGuid(), Service = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 12, 1);

    [Fact]
    public void AnEpisodeLinksThePersonToTheOrganizationAndToTheEmployer()
    {
        var episode = new Episode(Guid.NewGuid(), Alix, Service, Sam, "collaboration parlementaire", "Collaboratrice", new("2024", new(2024, 1, 1), "year"), null, Day, Day, true, []);
        var edges = Edges.Build([], [episode, episode with { Id = Guid.NewGuid(), Org = null, Other = null }], [], id => id, _ => null);
        Assert.Equal([("collaboration parlementaire", Service, false), ("travaille pour", Sam, true)], edges.Select(e => (e.Kind, e.To, e.ToPerson)));
        Assert.All(edges, e => Assert.Equal((Alix, episode.Id, "Collaboratrice", new DateOnly(2024, 1, 1), null), (e.From, e.Episode!.Value, e.Label, e.Start!.Value, e.End)));
    }

    // Une fonction ne vaut que pour les années où ses dates, ou une pièce, la disent exercée. Les deux pièces sont lues en 2025 et en 2026.
    [Theory]
    [InlineData("2023", "2024", false, "2023 2024")]
    [InlineData("2023", null, false, "2023 2024 2025 2026")]
    [InlineData("2023", null, true, "2023")]
    [InlineData(null, "2024", false, "2024")]
    [InlineData(null, null, false, "2025 2026")]
    [InlineData(null, null, true, "")]
    [InlineData("2024", "2023", false, "")]
    public void ALinkKeepsOnlyTheYearsItsDatesProve(string? start, string? end, bool ended, string years)
    {
        var fact = new Fact(Guid.NewGuid(), "source", "1", "fonction", Alix, Service, null, null, "Cheffe", null, null, null, null, null, null, new Dictionary<string, string>(), Day, Day);
        var episode = new Episode(Guid.NewGuid(), Alix, Service, null, "fonction", "Cheffe", On(start), On(end), Day.AddYears(-1), Day, true, [new(fact, ended ? ["fin"] : ["fonction"], true)]);
        Assert.Equal(years, string.Join(' ', Assert.Single(Edges.Build([], [episode], [], id => id, _ => null)).Years));

        static When? On(string? year) => year is null ? null : new(year, new(int.Parse(year), 1, 1), "year");
    }

    [Fact]
    public void AServiceIsLinkedOnceToTheOneItDependsOnByItsLatestProof()
    {
        var old = new Fact(Guid.NewGuid(), "source", "1", "rattachement", null, Service, null, Parent, null, null, null, null, null, null, null, new Dictionary<string, string>(), Day, Day);
        var recent = old with { Id = Guid.NewGuid(), Key = "2", LastSeen = Day.AddDays(7) };
        // Deux libellés réunis dans une même fiche ne donnent pas un organisme rattaché à lui-même.
        var loop = old with { Id = Guid.NewGuid(), OtherOrgId = Service };
        var edge = Assert.Single(Edges.Build([], [], [old, recent, loop], id => id, _ => null));
        Assert.Equal((Service, Parent, "2"), (edge.From, edge.To, edge.Fact!.Key));
    }

    // Une archive de 2026 contient des décrets de 1991 : le lien vaut pour l'année du décret.
    [Fact]
    public void ADecreeCountsForTheYearItIsPublished()
    {
        var decree = new Fact(Guid.NewGuid(), "source", "1", "autorité", null, Service, null, Parent, null, null, null, null, null, null, null, new Dictionary<string, string> { ["publié_le"] = "2017-05-25" }, Day, Day);
        var edge = Assert.Single(Edges.Build([], [], [decree], id => id, _ => null));
        Assert.Equal([2017], edge.Years);
        Assert.Null(edge.Start);
    }

    [Fact]
    public void ALinkReadInSeveralEditionsKeepsEveryYearWithTheProofThatGivesIt()
    {
        var old = new Fact(Guid.NewGuid(), "source", "ancien", "rattachement", null, Service, null, Parent, null, null, null, null, null, null, null, new Dictionary<string, string>(), new(2022, 7, 4), new(2023, 8, 1));
        var recent = old with { Id = Guid.NewGuid(), Key = "récent", FirstSeen = new(2023, 9, 1), LastSeen = new(2024, 11, 1) };
        // Une pièce qui n'ajoute aucune année n'ajoute aucun lien.
        var again = old with { Id = Guid.NewGuid(), Key = "bis", FirstSeen = new(2023, 1, 1) };
        var edges = Edges.Build([], [], [old, recent, again], id => id, _ => null);
        Assert.Equal([2022, 2023, 2024], edges.SelectMany(e => e.Years).Order());
        Assert.Equal(["ancien: 2022", "récent: 2023 2024"], edges.Select(e => $"{e.Fact!.Key}: {string.Join(' ', e.Years)}").Order(StringComparer.Ordinal));
        Assert.Equal(2, edges.DistinctBy(e => e.Id).Count());
    }

    [Fact]
    public async Task ALinkFallsWithItsProof()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020\n2;Jean;Exemple;;Chef;Service B;2019");
        await fixture.BuildAsync();
        await using (var db = await fixture.Database.Source.OpenConnectionAsync())
            await db.ExecuteAsync("""
                INSERT INTO live.edge (id, kind, from_kind, from_id, to_kind, to_id, claim_id, source, record_key, document_id, locator, excerpt)
                SELECT gen_random_uuid(), 'rattachement', 'organisme', id, 'organisme', id, gen_random_uuid(), 'essai', k, gen_random_uuid(), 'ligne', 'extrait'
                FROM live.org, (VALUES ('1'), ('9')) v (k) WHERE name = 'Service B'
                """);
        Assert.Equal(["Alix Fictive 1", "Jean Exemple 1"], await fixture.ReadAsync<string>("""
            SELECT p.name || ' ' || count(v.*) FROM live.edge e JOIN live.person p ON p.id = e.from_id JOIN live.episode_evidence v ON v.episode_id = e.episode_id GROUP BY p.name ORDER BY 1
            """));
        await Withdrawals.WithdrawAsync(fixture.Database.Source, "essai", "1", "Demande reçue.", fixture.Clock.Now, default);
        Assert.Equal(["fonction ", "rattachement 9"], await fixture.ReadAsync<string>("SELECT kind || ' ' || coalesce(record_key, '') FROM live.edge ORDER BY 1"));
    }

    // Une succession ne vaut que pour son année. Un groupe déclaré actif dure jusqu'à la dernière édition lue.
    [Theory]
    [InlineData("succession", "2018")]
    [InlineData("groupe", "2018 2019 2020")]
    public void AGroupLastsAsLongAsTheRegisterSaysSo(string kind, string years)
    {
        var link = new Fact(Guid.NewGuid(), "source", "1", kind, null, Service, null, Parent, null, "2018-05-01", new(2018, 5, 1), "day", null, null, null, new Dictionary<string, string>(), new(2020, 3, 1), new(2020, 3, 1));
        Assert.Equal(years, string.Join(' ', Assert.Single(Edges.Build([], [], [link], id => id, _ => null)).Years));
    }
}
