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

public sealed class BretagneRegionalCouncillorsTests
{
    private const string Csv = "DEMOTRACK_TEST_BRETAGNE_CSV";

    private sealed class BretagneFactAttribute : FactAttribute
    {
        public BretagneFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Csv)) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEMOTRACK_TEST_ANALYSIS_POSTGRES")))
                Skip = $"Configurer {Csv} et PostgreSQL pour la qualification de l’annuaire réservé.";
        }
    }

    [BretagneFact]
    public Task MaintainsTheMonthlyMandatesWithoutInferringADay() => WithDatabase(async (data, db) =>
    {
        var csv = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable(Csv)!);
        var snapshot = BretagneRegionalCouncillors.Read(csv);
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var accepted = await store.AcceptAsync(snapshot, default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
        const string visible = "SELECT count(*) FROM read_model.position";
        Assert.Equal(82, await db.ExecuteScalarAsync<int>(visible));
        Assert.Equal(82, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.position_observation AS seat
            JOIN ingestion.observation AS proof ON proof.id = seat.observation_id
            WHERE seat.effective_from IS NULL AND seat.mandate_basis IS NULL AND proof.locator LIKE '%(mois) = _%'
            """));
        Assert.Equal("unchanged", (await store.AcceptAsync(snapshot, default)).Outcome);
        await store.WithdrawAsync(snapshot.Source, "observation",
            snapshot.Observations.OfType<PositionObservation>().First().Evidence.ExternalId, default);
        await projection.RebuildAsync(snapshot.Source, default);
        Assert.Equal(81, await db.ExecuteScalarAsync<int>(visible));
    });
}

internal static class BretagneRegionalCouncillors
{
    private const string Edition = "08c9533c-474f-45b9-9684-1fbedcd6b681";
    private const string Sha256 = "d752b76ecaaca4926c1152186e97dca42d842f5f70393b4d2a0ba1648d9a0bc9";

    internal static ObservationSnapshot Read(byte[] csv)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(csv)) != Sha256)
            throw new InvalidDataException("Le CSV ne correspond pas à l’édition réservée.");

        var updated = new DateOnly(2021, 6, 28);
        var document = new ObservationDocument(Edition, "2021-07-02", "Région Bretagne",
            "Annuaire des élu·e·s 2015–2021", $"https://www.data.gouv.fr/api/1/datasets/r/{Edition}",
            "Licence Ouverte 2.0", DateTimeOffset.UtcNow, new(2021, 7, 2), Sha256);
        const string council = "insee:region:53";
        var observations = new List<Observation>
        {
            new OrganizationObservation(new("council", "Annuaire régional 2015–2021", "official_record", updated, []),
                council, "Conseil régional de Bretagne", "public_institution", "public", null, [], [council])
        };

        // This fixed export has one unquoted row per seat. No stable personal identifier is supplied.
        using var rows = new StringReader(Encoding.UTF8.GetString(csv));
        rows.ReadLine();
        var line = 1;
        while (rows.ReadLine() is { } row)
        {
            var fields = row.Split(';');
            var key = $"{Edition}:{++line}";
            var person = $"holder:{key}";
            var seat = $"seat:{key}";
            observations.Add(new PersonObservation(new(person, $"CSV {line}, Nom et Prénom", "official_record", updated, []),
                person, fields[2], fields[1]));
            // A start month is not an effective day. Keep the original value with its precision.
            var locator = $"CSV {line}, Fonction, Date de début du mandat (mois) = {fields[5]}";
            observations.Add(new PositionObservation(new(seat, locator, "official_record", updated, []),
                person, council, fields[8], "elected_mandate", "unknown"));
        }
        return new("bretagne-regional-councillors", document, observations, line - 1, 0,
            new Dictionary<string, int> { ["position"] = 82 });
    }
}
