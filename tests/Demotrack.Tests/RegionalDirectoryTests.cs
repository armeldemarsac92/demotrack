using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class RegionalDirectoryTests
{
    private const string Csv = "DEMOTRACK_TEST_REGIONAL_CSV";

    private sealed class RegionalFactAttribute : FactAttribute
    {
        public RegionalFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Csv)) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEMOTRACK_TEST_ANALYSIS_POSTGRES")))
                Skip = $"Configurer {Csv} et PostgreSQL pour la qualification des annuaires réservés.";
        }
    }

    [RegionalFact]
    public Task MaintainsTheDatedRolesWithoutInventingAMandateStart() => WithDatabase(async (data, db) =>
    {
        var path = Environment.GetEnvironmentVariable(Csv)!;
        var bretagne = RegionalDirectories.Bretagne(await File.ReadAllBytesAsync(Path.Combine(path, "regional.csv")));
        var loire = RegionalDirectories.PaysDeLaLoire(await File.ReadAllBytesAsync(Path.Combine(path, "independent.csv")));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        foreach (var snapshot in new[] { bretagne, loire })
        {
            var result = await store.AcceptAsync(snapshot, default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, snapshot.Source, result.Revision), default);
            Assert.Equal("unchanged", (await store.AcceptAsync(snapshot, default)).Outcome);
        }

        Assert.Equal(82, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position
            WHERE source = @Source AND effective_from IS NULL AND locator LIKE '%(mois) = _%'
            """, new { bretagne.Source }));
        Assert.Equal(93, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position
            WHERE source = @Source AND temporal_status = 'observed_current'
              AND locator LIKE '%prise de fonction = ' || effective_from::text
            """, new { loire.Source }));
        Assert.Equal(90, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position
            WHERE source = @Source AND effective_from = DATE '2021-07-23' AND locator LIKE '%élection = 2021-06-27,%'
            """, new { loire.Source }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.mandate_input"));

        await store.WithdrawAsync(loire.Source, "observation",
            loire.Observations.OfType<PositionObservation>().First().Evidence.SourceRecordId!, default);
        await projection.RebuildAsync(loire.Source, default);
        Assert.Equal(174, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
    });
}

internal static class RegionalDirectories
{
    internal static ObservationSnapshot Bretagne(byte[] csv) => Read(csv, "bretagne-regional-councillors",
        "08c9533c-474f-45b9-9684-1fbedcd6b681", "d752b76ecaaca4926c1152186e97dca42d842f5f70393b4d2a0ba1648d9a0bc9",
        "Région Bretagne", "Annuaire des élu·e·s 2015–2021", "Licence Ouverte 2.0", new(2021, 7, 2), new(2021, 6, 28),
        "insee:region:53", "Conseil régional de Bretagne", 82,
        row => (row[2], row[1], row[8], $"Date de début du mandat (mois) = {row[5]}", null, "unknown"));

    internal static ObservationSnapshot PaysDeLaLoire(byte[] csv) => Read(csv, "pays-de-la-loire-regional-councillors",
        "226b9614-b54d-4b7f-bc18-613198f059dd", "7e42ae5ac9aea129f89a4aa1586d6fd890024ebaddc3df18d18536ebeea82347",
        "Région des Pays de la Loire", "Élus au Conseil régional des Pays de la Loire 2021", "ODbL 1.0",
        new(2026, 10, 14), new(2026, 10, 14), "insee:region:52", "Conseil régional des Pays de la Loire", 93,
        row => (row[13], row[9], row[4], $"élection = {row[16]}, prise de fonction = {row[17]}",
            DateOnly.ParseExact(row[17], "yyyy-MM-dd", CultureInfo.InvariantCulture),
            row[20] is "VRAI" or "True" ? "observed_current" : "unknown"));

    private static ObservationSnapshot Read(byte[] csv, string source, string edition, string digest,
        string producer, string title, string license, DateOnly published, DateOnly observed,
        string council, string assembly, int minimum,
        Func<string[], (string Given, string Family, string Role, string Period, DateOnly? RoleStart, string Status)> read)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(csv)) != digest)
            throw new InvalidDataException("Le CSV ne correspond pas à l’édition réservée.");

        var document = new ObservationDocument(edition, published.ToString("O", CultureInfo.InvariantCulture), producer,
            title, $"https://www.data.gouv.fr/api/1/datasets/r/{edition}", license, DateTimeOffset.UtcNow, published, digest);
        var observations = new List<Observation>
        {
            new OrganizationObservation(new("council", title, "official_record", observed, []),
                council, assembly, "regional_council", "public", null, [], [council])
        };

        // Both pinned exports have one unquoted row per seat. Keep only the officeholder and the mandate.
        using var rows = new StringReader(Encoding.UTF8.GetString(csv));
        rows.ReadLine();
        var line = 1;
        while (rows.ReadLine() is { } row)
        {
            var entry = read(row.Split(';'));
            var key = $"{edition}:{++line}";
            var person = $"holder:{key}";
            observations.Add(new PersonObservation(new(person, $"CSV {line}", "official_record", observed, [], SourceRecordId: key),
                person, entry.Given, entry.Family));
            // Neither an election day nor a start month establishes the effective day of the elected mandate.
            var proof = new ObservationEvidence($"seat:{key}", $"CSV {line}, {entry.Period}", "official_record", observed, [],
                SourceRecordId: key);
            observations.Add(new PositionObservation(proof, person, council, entry.Role,
                "elected_mandate", entry.Status, entry.RoleStart));
        }
        return new(source, document, observations, line - 1, 0, new Dictionary<string, int> { ["position"] = minimum });
    }
}
