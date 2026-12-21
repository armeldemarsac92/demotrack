using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class PersonRegistrationTests
{
    [PostgreSqlFact]
    public Task OnlyCanonicalRegistrationsChooseThePrimaryAndAccountForAllWitnesses() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string authority = "register-x";
            const string identifier = "number-27.A";
            const string reference = authority + ":person:" + identifier;
            var primary = Person("observed-a", "technical-a", "native-a", "xml:person:1", new(authority, identifier, true));
            var alias = Person("observed-b", "technical-b", "native-b", "csv:row:5", new(authority, identifier, false));
            var homonym = Person("observed-c", "technical-c", identifier, "csv:row:6", new("register-y", identifier, false));
            var lookalike = Person("observed-d", reference, identifier, "csv:row:7", null);
            await Publish(dataSource, "collection-a", "Publisher A", "xml", 1, 'a', primary);
            // The producer and source may share the registration authority even
            // when the publication only reproduces another register's record.
            await Publish(dataSource, authority, authority, "csv", 1, 'b', alias, homonym, lookalike);

            Task<Guid> Id(string source, PersonObservation person) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @SourceEntityId
                """, new { source, person.SourceEntityId });
            var anchorId = await Id("collection-a", primary);
            var aliasId = await Id(authority, alias);
            Task<int> Decisions(string state) => db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'exact_provider_id' AND state = @state
                """, new { state });
            async Task<(Guid, Guid, string)[]> Links() => (await db.QueryAsync<(Guid, Guid, string)>("""
                SELECT link.canonical_id, link.alias_id, candidate.reference_id
                FROM read_model.current_person_link link
                JOIN knowledge.identity_candidate candidate ON (candidate.claimant_id, candidate.subject_id) =
                    (link.canonical_id, link.alias_id) AND candidate.state = 'confirmed'
                WHERE candidate.method = 'exact_provider_id'
                """)).ToArray();
            Assert.Equal((anchorId, aliasId, reference), Assert.Single(await Links()));
            Assert.Equal(1, await Decisions("confirmed"));

            var competingPrimary = Person("competing-a", "technical-e", "native-e", "json:person:2", new(authority, identifier, true));
            await Publish(dataSource, "collection-c", "Publisher C", "json", 1, 'c', competingPrimary);
            Assert.Equal(2, await Decisions("ambiguous"));
            Assert.Empty(await Links());

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("collection-c", "observation", competingPrimary.Evidence.ExternalId, default);
            Assert.Equal((anchorId, aliasId, reference), Assert.Single(await Links()));

            var competingReference = Person("competing-b", "technical-f", "native-f", "json:person:3", new(authority, identifier, false));
            await Publish(dataSource, "collection-c", "Publisher C", "json", 2, 'd', competingReference);
            Assert.Equal(2, await Decisions("ambiguous"));
            Assert.Empty(await Links());
            await store.WithdrawAsync("collection-c", "document", "edition:collection-c:2", default);
            Assert.Equal((anchorId, aliasId, reference), Assert.Single(await Links()));

            // A surviving historical decision is insufficient for publication
            // when the recorded reference no longer matches its typed proofs.
            await db.ExecuteAsync("UPDATE knowledge.identity_candidate SET reference_id = 'stale' WHERE state = 'confirmed'");
            Assert.Empty(await Links());
            Assert.True((await new IdentityOperations(dataSource).ReconcileAsync(default)).Changed);
            Assert.Equal((anchorId, aliasId, reference), Assert.Single(await Links()));

            await db.ExecuteAsync("UPDATE knowledge.identity_candidate SET state = 'superseded' WHERE state = 'confirmed'");
            Assert.Empty(await Links());
            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(authority, default));
            Assert.Equal((anchorId, aliasId, reference), Assert.Single(await Links()));

            await Publish(dataSource, authority, authority, "csv", 2, 'e', homonym, lookalike);
            Assert.Empty(await Links());
            Assert.Equal(0, await Decisions("confirmed"));
            Assert.Equal(0, await Decisions("ambiguous"));
            Assert.Equal(3, await Decisions("superseded"));
        });

    [PostgreSqlFact]
    public Task TwoTechnicalRecordsInOneDocumentCannotCorroborateEachOther() =>
        WithDatabase(async (dataSource, db) =>
        {
            var primary = Person("row-a", "entry-a", "A", "line 1", new("register-x", "17", true));
            var copy = Person("row-b", "entry-b", "B", "line 2", new("register-x", "17", false));
            await Publish(dataSource, "combined-roster", "Roster", "csv", 1, 'a', primary, copy);

            Assert.Equal("ambiguous", await db.QuerySingleAsync<string>("SELECT state FROM knowledge.identity_candidate"));
            await db.ExecuteAsync("UPDATE knowledge.identity_candidate SET state = 'confirmed'");
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM read_model.current_person_link)"));
        });

    private static readonly DateOnly ObservedOn = new(2026, 1, 1);

    private static PersonObservation Person(string observation, string key, string record, string locator,
        PersonRegistration? registration) => new(
        new ObservationEvidence(observation, locator, "official_record", ObservedOn, [], SourceRecordId: record),
        key, "Camille", "Exemple", OfficialId: registration);

    private static async Task Publish(NpgsqlDataSource dataSource, string source, string producer, string format,
        int edition, char digest, params Observation[] observations)
    {
        var document = new ObservationDocument($"edition:{source}:{edition}", edition.ToString(), producer, "Registre",
            $"https://example.test/{source}/{edition}.{format}", "Test", DateTimeOffset.UtcNow, ObservedOn.AddDays(edition), new string(digest, 64));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        Assert.Equal("accepted", accepted.Outcome);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
