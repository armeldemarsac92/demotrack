using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class PositionTypeCatalogTests
{
    [PostgreSqlTest.PostgreSqlFact]
    public Task TypesConnusProposesConcurrentsEtMasques() => PostgreSqlTest.WithDatabase(async (dataSource, db) =>
    {
        var token = CancellationToken.None;
        var snapshots = new SnapshotStore(dataSource);
        var existing = await snapshots.AcceptAsync(Snapshot("imported", "mediation"), token);
        var known = await snapshots.AcceptAsync(Snapshot("known", "documented_position", "Fonction ministerielle"), token);
        var imported = await snapshots.AcceptAsync(Snapshot("reuse-import", "documented_position", " MÉDIATION "), token);
        var proposals = await Task.WhenAll(
            snapshots.AcceptAsync(Snapshot("first", "documented_position", "Délégué à la médiation"), token),
            snapshots.AcceptAsync(Snapshot("second", "documented_position", " DELEGUE  A LA MEDIATION "), token));
        var hidden = await snapshots.AcceptAsync(Snapshot("hidden", "documented_position", "Type non divulgué", false), token);
        var hiddenImported = await snapshots.AcceptAsync(Snapshot("hidden-imported", "private_imported_role", publish: false), token);
        var invalid = await snapshots.AcceptAsync(Snapshot("invalid", "documented_position", "Type\0non admissible"), token);
        var planned = Snapshot("planned", "documented_position", "Projet confidentiel");
        var plannedPosition = (PositionObservation)planned.Observations[1];
        var plannedResult = await snapshots.AcceptAsync(planned with
        {
            Observations = [planned.Observations[0], plannedPosition with { TemporalStatus = "planned" }]
        }, token);
        Assert.All(proposals, result => Assert.Equal("accepted", result.Outcome));

        Task<string> Stored(SnapshotResult result) => db.QuerySingleAsync<string>("""
            SELECT position_kind FROM ingestion.position_observation WHERE batch_id = @BatchId
            """, new { result.BatchId });
        Assert.Equal("mediation", await Stored(existing));
        Assert.Equal("mediation", await Stored(imported));
        Assert.Equal("ministerial_office", await Stored(known));
        Assert.Equal("documented_position", await Stored(hidden));
        Assert.Equal("private_imported_role", await Stored(hiddenImported));
        Assert.Equal("documented_position", await Stored(invalid));
        Assert.Equal("documented_position", await Stored(plannedResult));
        var proposedCode = await Stored(proposals[0]);
        Assert.StartsWith("openai_", proposedCode);
        Assert.Equal(proposedCode, await Stored(proposals[1]));
        var types = await PositionTypeCatalog.ReadAsync(db, null, token);
        Assert.Single(types, type => type.Code == proposedCode);
        Assert.DoesNotContain(types, type => type.Code == "private_imported_role" || type.Label == "Projet confidentiel");
        Assert.DoesNotContain(types, type => type.Label == "Type non divulgué");
        Assert.False(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM ingestion.position_type WHERE label IN ('Type non divulgué', 'Projet confidentiel'))
            """));

        var admittedType = Assert.Single(types, type => type.Code == proposedCode);
        var correction = (PositionObservation)Snapshot("correction", "documented_position", " DELEGUE A LA MEDIATION ").Observations[1];
        Assert.True(await PositionTypeCatalog.MatchesAdmittedTypeAsync(db, null, correction, proposedCode, admittedType.Label, token));
        Assert.False(await PositionTypeCatalog.MatchesAdmittedTypeAsync(db, null,
            correction with { PositionTypeLabel = "Conseiller" }, proposedCode, admittedType.Label, token));

        await snapshots.WithdrawAsync("test-position-types-first", "observation", "position", token);
        Assert.Contains(await PositionTypeCatalog.ReadAsync(db, null, token), type => type.Code == proposedCode);
        await snapshots.WithdrawAsync("test-position-types-second", "observation", "position", token);
        Assert.DoesNotContain(await PositionTypeCatalog.ReadAsync(db, null, token), type => type.Code == proposedCode);

        var repeated = await snapshots.AcceptAsync(Snapshot("reused-retired", proposedCode, admittedType.Label), token);
        Assert.Equal(proposedCode, await Stored(repeated));
        const string current = "délégué à la médiation";
        var newer = await snapshots.AcceptAsync(Snapshot("another-proof", "documented_position", current), token);
        Assert.Equal(proposedCode, await Stored(newer));
        await snapshots.WithdrawAsync("test-position-types-reused-retired", "observation", "position", token);
        Assert.Equal(current, Assert.Single(await PositionTypeCatalog.ReadAsync(db, null, token),
            type => type.Code == proposedCode).Label);
    });

    private static ObservationSnapshot Snapshot(string suffix, string kind, string? proposal = null, bool publish = true)
    {
        var source = "test-position-types-" + suffix;
        var document = new ObservationDocument(source, "1", "test", "Fonctions documentées", "https://example.test",
            "test", DateTimeOffset.UtcNow, null, new string('a', 64));
        var person = new PersonObservation(new("person", "person", "assertion", null, []), "person", "Prénom", "Test");
        var position = new PositionObservation(new("position", "position", "assertion", null, [], publish), "person", null,
            "Fonction documentée", kind, "unknown", PositionTypeLabel: proposal);
        return new(source, document, [person, position], 2, 0, new Dictionary<string, int>());
    }
}
