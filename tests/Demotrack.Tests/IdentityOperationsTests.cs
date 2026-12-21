using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityOperationsTests
{
    [PostgreSqlFact]
    public Task AuditAndExclusionPreserveSourceIdentityAndFirstProofAcrossRestore() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string authority = "assemblee";
            const string archive = "assemblee-archives";
            const string key = "assemblee:person:PA999991";
            var audit = new IdentityCandidateAudit(dataSource);
            var exclusions = new IdentityExclusions(dataSource);
            var manifest = """
                [{
                  "left": {"source":"assemblee","sourceEntityId":"assemblee:person:PA999991"},
                  "right":{"source":"assemblee-archives","sourceEntityId":"assemblee:person:PA999991"},
                  "reason":"Vérification d’une homonymie"
                }]
                """;
            Task<int> Exclude(bool restore) => exclusions.ApplyAsync(restore, new StringReader(manifest), default);

            Assert.Equal(1, await Exclude(false));
            Assert.Equal(0, await Exclude(false));
            PersonObservation Person(string pa, bool isPrimary) => new(
                new ObservationEvidence(pa, "fiche", "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: pa),
                "assemblee:person:" + pa, "Camille", "Exemple", OfficialId: new PersonRegistration(authority, pa, isPrimary));
            await Publish(dataSource, authority, [Person("PA999991", isPrimary: true)]);
            await Publish(dataSource, archive, [Person("PA999991", isPrimary: false), Person("PA999992", isPrimary: false)]);

            Task<Guid> Identity(string source) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key
                """, new { source, key });
            var anchor = await Identity(authority);
            var alias = await Identity(archive);
            Task<Guid> Resolve() => db.QuerySingleAsync<Guid>("SELECT read_model.directory_visible_anchor(@alias)", new { alias });
            Task<int> Links() => db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link");
            Task<(long, long, Guid?)> FirstProof() => db.QuerySingleAsync<(long, long, Guid?)>("""
                SELECT claim_observation_id, decision_observation_id, source_event_id
                FROM knowledge.identity_first_proof WHERE method = 'exact_provider_id'
                """);
            var first = await FirstProof();
            Assert.NotNull(first.Item3);
            Assert.Equal(0, await Links());
            Assert.Equal(alias, await Resolve());
            Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.published_identity WHERE kind = 'person'"));

            var page = await audit.AuditAsync(default, limit: 2);
            Assert.True(page.HasMore);
            Assert.Equal(2, page.Candidates);
            Assert.False((await audit.AuditAsync(default, limit: 2)).HasMore);
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 2
                """));
            Assert.Equal(0, await Links());

            Assert.Equal(1, await Exclude(true));
            Assert.Equal(1, await Links());
            Assert.Equal(anchor, await Resolve());
            Assert.Equal(1, await exclusions.ApplyAsync(false, anchor.ToString(), default));
            Assert.Equal(0, await Links());
            Assert.Equal(1, await exclusions.ApplyAsync(true, anchor.ToString(), default));
            Assert.Equal(1, await Links());
            Assert.Equal(first, await FirstProof());

            await db.ExecuteAsync("UPDATE knowledge.identity_candidate SET state = 'superseded' WHERE method = 'exact_provider_id'");
            Assert.Equal(0, await Links());
            var reconciliation = new IdentityOperations(dataSource);
            Assert.True((await reconciliation.ReconcileAsync(default)).Changed);
            Assert.Equal(1, await Links());
            await using var services = IdentityServices(dataSource);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await DrainScheduledReconciliation(services, deadline.Token);
            Assert.Equal(first, await FirstProof());
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_reconciliation_run WHERE scheduled <> changed
                """));

            Assert.Equal(1, await Exclude(false));
            await new SnapshotStore(dataSource).WithdrawAsync(archive, "observation", "PA999991", default);
            Assert.Equal(1, await Exclude(true));
            Assert.Equal(0, await Links());
            Assert.Equal(first, await FirstProof());
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_exclusion WHERE restored_at IS NOT NULL AND reason IS NOT NULL
                    AND restoration_reason IS NOT NULL
                """));
        });

    [PostgreSqlFact]
    public Task ScheduledReconciliationIsSharedAcrossReplicasAndRestartsAndReactsToEvidence() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string authority = "assemblee";
            const string archive = "assemblee-archives";
            const string pa = "PA999991";
            PersonObservation Person(bool isPrimary) => new(
                new ObservationEvidence(pa, "fiche", "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: pa),
                "assemblee:person:" + pa, "Camille", "Exemple", OfficialId: new PersonRegistration(authority, pa, isPrimary));
            Task<int> ScheduledRuns() => db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.identity_reconciliation_run WHERE scheduled");
            Task<int> Links() => db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link");
            Task SupersedeProviderLinks() => db.ExecuteAsync(
                "UPDATE knowledge.identity_candidate SET state = 'superseded' WHERE method = 'exact_provider_id'");

            await Publish(dataSource, authority, [Person(isPrimary: true)]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using (var first = IdentityServices(dataSource))
            await using (var replica = IdentityServices(dataSource))
            {
                await Task.WhenAll(DrainScheduledReconciliation(first, deadline.Token),
                    DrainScheduledReconciliation(replica, deadline.Token));
                Assert.Equal(1, await ScheduledRuns());
                Assert.Equal(0, await Links());
            }

            await using var restarted = IdentityServices(dataSource);
            await DrainScheduledReconciliation(restarted, deadline.Token);
            Assert.Equal(1, await ScheduledRuns());

            await Publish(dataSource, archive, [Person(isPrimary: false)]);
            await SupersedeProviderLinks();
            Assert.Equal(0, await Links());
            await DrainScheduledReconciliation(restarted, deadline.Token);
            Assert.Equal(2, await ScheduledRuns());
            Assert.Equal(1, await Links());

            await SupersedeProviderLinks();
            Assert.Equal(0, await Links());
            Assert.Equal(0, await CanonicalHost.RunCommandAsync(["identity", "reconcile"], restarted, deadline.Token));
            Assert.Equal(1, await Links());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.identity_reconciliation_run WHERE NOT scheduled AND changed"));

            await new SnapshotStore(dataSource).WithdrawAsync(archive, "observation", pa, deadline.Token);
            await DrainScheduledReconciliation(restarted, deadline.Token);
            Assert.Equal(3, await ScheduledRuns());
            Assert.Equal(0, await Links());
            await DrainScheduledReconciliation(restarted, deadline.Token);
            Assert.Equal(3, await ScheduledRuns());
        });

    [PostgreSqlFact]
    public Task AWithdrawalCanCommitBetweenReferencePagesWithoutLosingOtherDecisions() =>
        WithDatabase(async (dataSource, db) =>
        {
            var day = new DateOnly(2026, 1, 1);
            var people = Enumerable.Range(800001, 101).Select(index =>
            {
                var id = "PA" + index;
                return new PersonObservation(
                    new ObservationEvidence(id, "fiche", "official_record", day, [], SourceRecordId: id),
                    "assemblee:person:" + id, "Camille", "Exemple", OfficialId: new PersonRegistration("assemblee", id, IsPrimary: true));
            }).ToArray();
            await Publish(dataSource, "assemblee", people);
            await Publish(dataSource, "assemblee-archives", people.Select(person =>
                person with { OfficialId = person.OfficialId! with { IsPrimary = false } }).ToArray());
            Task<int> Links() => db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link");
            Assert.Equal(101, await Links());
            await db.ExecuteAsync("""
                UPDATE knowledge.identity_candidate SET state = 'superseded'
                WHERE method = 'exact_provider_id' AND reference_id IN ('assemblee:person:PA800002','assemblee:person:PA800101')
                """);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Assert.True(await new IdentityOperations(dataSource).ReconcileNextAsync(timeout.Token));
            Assert.Equal(100, await Links());
            await new SnapshotStore(dataSource).WithdrawAsync("assemblee-archives", "observation", "PA800001", timeout.Token);
            Assert.Equal(99, await Links());
            var restarted = new IdentityOperations(dataSource);
            while (await restarted.ReconcileNextAsync(timeout.Token))
                timeout.Token.ThrowIfCancellationRequested();
            Assert.Equal(100, await Links());
            Assert.Equal(101, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_first_proof"));
        });

    private static ServiceProvider IdentityServices(NpgsqlDataSource dataSource)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(dataSource);
        IdentityJobs.Register(services);
        return services.BuildServiceProvider();
    }

    private static async Task DrainScheduledReconciliation(IServiceProvider services, CancellationToken token)
    {
        var job = EnrichmentCatalog.Scheduled(new ConfigurationBuilder().Build()).Single(job => job.Kind == "identity");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var outcome = await job.Run(services, token);
            if (outcome == "idle")
                return;
            Assert.Equal("more", outcome);
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
    }

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations)
    {
        var day = new DateOnly(2026, 1, 1);
        var document = new ObservationDocument(source, "1", "Test", "Registre", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, day, DocumentExtraction.Digest(source));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
