using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityExclusionsTests
{
    [PostgreSqlFact]
    public Task GroupReviewSeparatesEveryMemberAndLiftsOnlyItsOwnExclusions() => WithDatabase(async (dataSource, db) =>
    {
        const string directory = "annuaire", official = "publication", dossier = "dossier", other = "autre";
        const string directoryKey = "annuaire:person:1", officialKey = "publication:person:1", dossierKey = "dossier:person:1";
        const string role = "Ministre des archives", ministry = "Ministère des archives";
        const string text = "JORFTEXT999999999991", article = "JORFARTI999999999992";
        const string reference = "https://www.legifrance.gouv.fr/jorf/id/" + text;
        var start = new DateOnly(2025, 1, 2);
        var observed = start.AddDays(1);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        var exclusions = new IdentityExclusions(dataSource);
        ObservationEvidence Proof(string key) => new(key, "Repère " + key, "official_record", observed, []);
        PersonObservation Person(ObservationEvidence evidence, string key) =>
            new(evidence with { ExternalId = key }, key, "Alix", "Exemple");
        OrganizationObservation Office(ObservationEvidence evidence) => new(evidence with { ExternalId = "office" },
            "office", ministry, "public_body", "public", null, [], []);
        var filing = new ObservationEvidence("filing", "Déclaration", "declaration", null, [], SourceRecordId: "filing");
        var assignment = Proof("assignment") with { References = [reference] };
        var appointment = Proof("appointment") with { AssertionKind = "official_decision", ObservedOn = start, References = [reference] };

        await Publish(dossier, 'a', [Person(Proof(dossierKey), dossierKey), Office(filing),
            new DeclarationObservation(filing, dossierKey, "filing", "1", "DI", null, null),
            new PositionObservation(filing with { ExternalId = "declared-mandate", Locator = "Déclaration/mandat" },
                dossierKey, "office", role, "public_mandate", "unknown", start, EffectiveFromPrecision: "day")]);
        await Publish(directory, 'b', [Person(assignment, directoryKey), Office(assignment),
            new PositionObservation(assignment, directoryKey, "office", role, "administrative_assignment", "observed_current", start,
                EffectiveFromPrecision: "day")]);
        await Publish(official, 'c', [Person(appointment, officialKey),
            new NominalDecisionObservation(appointment, officialKey, "nomination", text, article, "Décret fictif",
                $"Alix Exemple est nommée {role}.", start, start, start, GovernmentRole: role, IdentifierAuthority: "jorf")], scoped: true);
        await Publish(other, 'd', [Person(Proof(officialKey), officialKey)]);
        var anchor = await Holder(directory);
        var appointed = await Holder(official);
        var declarant = await Holder(dossier);
        var expectedLinks = new[] { (anchor, appointed), (anchor, declarant) }.Order().ToArray();
        Assert.Equal(expectedLinks, await Links());

        const string independent = """
            [{"left":{"source":"annuaire","sourceEntityId":"annuaire:person:1"},
              "right":{"source":"autre","sourceEntityId":"publication:person:1"}}]
            """;
        const string groupPair = """
            [{"left":{"source":"publication","sourceEntityId":"publication:person:1"},
              "right":{"source":"dossier","sourceEntityId":"dossier:person:1"}}]
            """;
        const string outsidePair = """
            [{"left":{"source":"dossier","sourceEntityId":"dossier:person:1"},
              "right":{"source":"autre","sourceEntityId":"publication:person:1"}}]
            """;
        var mixedRevocation = outsidePair[..^1] + "," + groupPair[1..];
        var mixedRestoration = independent[..^1] + "," + groupPair[1..];
        Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(independent), default));
        Assert.Equal(0, await exclusions.ApplyAsync(false, new StringReader(independent), default));
        Assert.Equal(0, await exclusions.ApplyAsync(false, "canonical:person:" + officialKey, default));
        Assert.Equal(3, await exclusions.ApplyAsync(false, appointed.ToString(), default));
        Assert.Equal(0, await exclusions.ApplyAsync(false, appointed.ToString(), default));
        Assert.Empty(await Links());
        var review = await db.QueryAsync<(string Left, string Right, Guid ReviewId)>("""
            SELECT left_source, right_source, review_id FROM knowledge.identity_exclusion
            WHERE review_id IS NOT NULL AND restored_at IS NULL ORDER BY left_source, right_source
            """);
        Assert.Equal(new[] { (directory, dossier), (directory, official), (dossier, official) },
            review.Select(row => (row.Left, row.Right)));
        Assert.Single(review.Select(row => row.ReviewId).Distinct());
        await Assert.ThrowsAsync<InvalidDataException>(() => exclusions.ApplyAsync(false, new StringReader(groupPair), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => exclusions.ApplyAsync(false, new StringReader(mixedRevocation), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => exclusions.ApplyAsync(true, new StringReader(groupPair), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => exclusions.ApplyAsync(true, new StringReader(mixedRestoration), default));
        Assert.Equal(4, await ActiveExclusions());
        Assert.Empty(await Links());
        Assert.Equal(3, await exclusions.ApplyAsync(true, "canonical:person:" + directoryKey, default));
        Assert.Equal(expectedLinks, await Links());
        Assert.Equal(1, await ActiveExclusions());

        // An independent veto also prevents a later group review over the excluded members.
        Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(groupPair), default));
        Assert.Empty(await Links());
        Assert.Equal(0, await exclusions.ApplyAsync(false, appointed.ToString(), default));
        Assert.Equal(0, await exclusions.ApplyAsync(true, appointed.ToString(), default));
        Assert.Equal(2, await ActiveExclusions());
        Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(groupPair), default));
        Assert.Equal(expectedLinks, await Links());

        Assert.Equal(3, await exclusions.ApplyAsync(false, "canonical:person:" + directoryKey, default));
        await store.WithdrawAsync(official, "document", article, default);
        Assert.Equal(3, await exclusions.ApplyAsync(true, declarant.ToString(), default));
        Assert.Equal(0, await exclusions.ApplyAsync(true, declarant.ToString(), default));
        Assert.Empty(await Links());
        Assert.Equal(1, await ActiveExclusions());
        Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(independent), default));
        Assert.Equal(0, await ActiveExclusions());

        Task<Guid> Holder(string source) => db.QuerySingleAsync<Guid>(
            "SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'person'", new { source });
        async Task<(Guid, Guid)[]> Links() => (await db.QueryAsync<(Guid, Guid)>(
            "SELECT canonical_id, alias_id FROM read_model.current_person_link")).Order().ToArray();
        Task<int> ActiveExclusions() => db.QuerySingleAsync<int>(
            "SELECT count(*) FROM knowledge.identity_exclusion WHERE restored_at IS NULL");
        async Task Publish(string source, char digest, Observation[] rows, bool scoped = false)
        {
            var document = new ObservationDocument(source, "1", source, "Pièce fictive", "https://example.test/" + source,
                "Licence ouverte", DateTimeOffset.UtcNow, observed, new string(digest, 64));
            var accepted = await store.AcceptAsync(new ObservationSnapshot(source, document, rows, rows.Length, 0, new Dictionary<string, int>())
            { Overlapping = scoped }, default, scope: scoped ? source : "");
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task ManifestRejectsDuplicatedAndUnknownPropertiesBeforeChangingState() => WithDatabase(async (dataSource, db) =>
    {
        var exclusions = new IdentityExclusions(dataSource);
        const string left = """
            "left":{"source":"assemblee","sourceEntityId":"assemblee:person:1"}
            """;
        const string right = """
            "right":{"source":"assemblee-archives","sourceEntityId":"assemblee:person:1"}
            """;
        foreach (var manifest in new[]
        {
            "[{" + left + "," + right + "," + left + "}]",
            "[{" + left + "," + right + ",\"unrecognized\":true}]"
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => exclusions.ApplyAsync(false, new StringReader(manifest), default));
        Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.identity_exclusion"));
    });
}
