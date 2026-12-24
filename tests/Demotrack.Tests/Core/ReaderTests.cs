using Dapper;
using Demotrack.Core.Reading;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ReaderTests
{
    private const string First = "1;Alix;Fictive;P1;Directrice;Service A;2020-03-01\n2;Jean;Exemple;;Chef de bureau;Service B;2019";
    private const string Second = "1;Alix;Fictive;P1;Directrice;Service A;2020-03-01\nligne abîmée";

    [Fact]
    public async Task AFictionalReaderCrossesTheWholeChain()
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = await fixture.DeliverAsync("essai", new(2026, 12, 1), First);

        Assert.Null(result.Error);
        Assert.Equal(new Dictionary<string, int> { ["activity"] = 1, ["claim"] = 2, ["org_mention"] = 2, ["participation"] = 2, ["person_mention"] = 2 }, result.Counts);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var row = await db.QuerySingleAsync<(string, string, string, string, string, string, string)>("""
            SELECT p.raw_name, p.identifiers ->> 0, c.title, o.label, c.starts_raw, c.starts_precision, c.locator || ' de ' || d.external_id
            FROM core.claim c JOIN core.person_mention p ON p.id = c.person_id JOIN core.org_mention o ON o.id = c.org_id
            JOIN core.document d ON d.id = c.document_id WHERE c.record_key = '2' OR c.record_key = '1' ORDER BY c.record_key LIMIT 1
            """);
        Assert.Equal(("Alix Fictive", """{"value": "P1", "authority": "essai"}""", "Directrice", "Service A", "2020-03-01", "day", "ligne 1 de essai"), row);
    }

    [Fact]
    public async Task ARowMissingFromANewEditionKeepsItsLastPresence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), First);
        var second = await fixture.DeliverAsync("essai", new(2026, 12, 8), Second);
        Assert.Equal(1, second.Counts["rejet : ligne incomplète"]);

        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        Assert.Equal([("1", "2026-12-01", "2026-12-08"), ("2", "2026-12-01", "2026-12-01")],
            await db.QueryAsync<(string, string, string)>("SELECT record_key, first_seen::text, last_seen::text FROM core.claim ORDER BY 1"));
    }

    [Fact]
    public async Task ReadingEveryFileAgainInAnyOrderGivesExactlyTheSameRows()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), First);
        await fixture.DeliverAsync("essai", new(2026, 12, 8), Second);
        var expected = await DumpAsync(fixture);

        // Nouvelle version du lecteur : les lignes sont effacées, les deux fichiers sont relus.
        var again = Assert.Single(await fixture.ReadAsync(new FakeSource("essai") { Version = 2 }));
        Assert.Equal((2, null), (again.Documents, again.Error));
        Assert.Equal(expected, await DumpAsync(fixture));

        await using var reversed = await Fixture.CreateAsync();
        await reversed.DeliverAsync("essai", new(2026, 12, 8), Second);
        await reversed.DeliverAsync("essai", new(2026, 12, 1), First);
        Assert.Equal(expected, await DumpAsync(reversed));
    }

    [Theory]
    [InlineData("2024-07-18T00:00:00.000+02:00", "2024-07-18", "day")]
    [InlineData("18/07/2024", "2024-07-18", "day")]
    [InlineData("07/2024", "2024-07-01", "month")]
    [InlineData("2024", "2024-01-01", "year")]
    [InlineData("été 2024", null, null)]
    public void ADateKeepsItsTextAndItsPrecision(string raw, string? value, string? precision) =>
        Assert.Equal(new SourceDate(raw, value is null ? null : DateOnly.Parse(value), precision), SourceDate.Parse(raw));

    [Fact]
    public void ABirthDateNeverReachesALog() =>
        Assert.DoesNotContain("1970", new PersonMention("1", "l", "e", "Alix Fictive", "Alix", "Fictive") { Birth = "1970-01-01" }.ToString());

    private static async Task<string> DumpAsync(Fixture fixture)
    {
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var rows = new List<string>();
        foreach (var table in new[] { "person_mention", "org_mention", "claim", "activity", "participation" })
            rows.AddRange(await db.QueryAsync<string>($"SELECT '{table} ' || to_jsonb(t)::text FROM core.{table} t ORDER BY 1"));
        return string.Join('\n', rows);
    }
}
