using System.Data;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ProfileIdentityTests
{
    [PostgreSqlFact]
    public Task SharedProfileKeyRequiresThePublishedRegistrationLink() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string key = "legacy-record:27-A";
            const string primarySource = "collection-z";
            const string peerSource = "collection-a";
            await Publish(dataSource, primarySource, "Publisher Z", "xml", 'a',
                Person("row-1", key, "Camille", new("register-x", "27.A", true)));
            await Publish(dataSource, peerSource, "Publisher A", "csv", 'b',
                Person("row-4", key, "Camille Anne", new("register-x", "27.A", false)));

            Task<Guid> Id(string source) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key
                """, new { source, key });
            var primaryId = await Id(primarySource);
            var peerId = await Id(peerSource);
            async Task<Guid[]?> Members(string requested)
            {
                await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead);
                var members = await CanonicalReads.PersonMembersAsync(db, tx, requested, default);
                await tx.CommitAsync();
                return members;
            }

            Assert.Equal(new[] { primaryId, peerId }, await Members(key));
            Assert.Equal(new[] { peerId }, await Members(peerId.ToString()));

            var exclusions = new IdentityExclusions(dataSource);
            var denied = JsonSerializer.Serialize(new[]
            {
                new
                {
                    left = new { source = primarySource, sourceEntityId = key },
                    right = new { source = peerSource, sourceEntityId = key },
                    reason = "Deux personnes distinctes"
                }
            });
            Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(denied), default));
            Assert.Null(await Members(key));
            Assert.Equal(new[] { peerId }, await Members(peerId.ToString()));
            Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(denied), default));
            Assert.Equal(new[] { primaryId, peerId }, await Members(key));

            await Publish(dataSource, "collection-c", "Publisher C", "json", 'c',
                Person("row-9", key, "Camille", null));
            Assert.Null(await Members(key));
            await new SnapshotStore(dataSource).WithdrawAsync(peerSource, "observation", "row-4", default);
            await new SnapshotStore(dataSource).WithdrawAsync("collection-c", "observation", "row-9", default);
            Assert.Equal(new[] { primaryId }, await Members(key));
        });

    private static readonly DateOnly ObservedOn = new(2026, 1, 1);

    private static PersonObservation Person(string observation, string key, string name, PersonRegistration? registration) =>
        new(new ObservationEvidence(observation, $"line:{observation}", "official_record", ObservedOn, [],
            SourceRecordId: observation), key, name, "Exemple", OfficialId: registration);

    private static async Task Publish(NpgsqlDataSource dataSource, string source, string producer, string format,
        char digest, PersonObservation person)
    {
        var document = new ObservationDocument($"edition:{source}", "1", producer, "Registre",
            $"https://example.test/{source}.{format}", "Test", DateTimeOffset.UtcNow, ObservedOn, new string(digest, 64));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, [person], 1, 0, new Dictionary<string, int>()), default);
        Assert.Equal("accepted", accepted.Outcome);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
