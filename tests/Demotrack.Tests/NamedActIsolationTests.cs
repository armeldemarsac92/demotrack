using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;
using static Demotrack.Tests.NamedActTests;

namespace Demotrack.Tests;

public sealed class NamedActIsolationTests
{
    [PostgreSqlFact]
    public Task AnUnrelatedProjectionCanCommitWhileACitedActAwaitsItsLock() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = new ActIdentifier("autorite", "42", new DateOnly(2024, 1, 15));
            var later = new ActIdentifier("commission", "7", new DateOnly(2024, 3, 10));

            var citation = await Accept(Publication("rapport", 'a', new NamedAct(later, "subject", [earlier])));
            await projection.ProjectAsync(citation, default);
            var cited = await Accept(Publication("registre", 'b', new NamedAct(earlier, "subject", [])));
            var unrelated = await Accept(Publication("independant", 'c', null));
            Assert.Empty(await Links());

            await db.ExecuteAsync("""
                WITH catalogue AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('hatvp-parliament-proofs', 'index', '1', 'HATVP', 'Références', @url, 'Test', now(), repeat('e', 64))
                    RETURNING source, id
                )
                INSERT INTO ingestion.hatvp_parliament_index (source, document_id, observed_at)
                SELECT source, id, now() FROM catalogue
                """, new { url = HatvpParliamentReferences.ListUrl });
            await using var blocker = await dataSource.OpenConnectionAsync();
            await using var held = await blocker.BeginTransactionAsync();
            // Hold the historic shared lock as well as the cited block. Neither
            // should delay this unrelated person-only edition.
            await blocker.ExecuteAsync("""
                SELECT pg_advisory_xact_lock(hashtextextended(jsonb_build_array(@actId::text, 'subject'::text)::text, 513247));
                SELECT pg_advisory_xact_lock(501794120947239668);
                """, new { actId = earlier.Key }, held);

            var dependent = projection.ProjectAsync(cited, default);
            Task independent = Task.CompletedTask;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                // Observe a real advisory lock wait before starting the second projection.
                while (await WaitingProjections() == 0)
                {
                    Assert.False(dependent.IsCompleted, "Expected the cited act projection to wait for its lock.");
                    await Task.Delay(20, timeout.Token);
                }

                independent = projection.ProjectAsync(unrelated, default);
                while (!independent.IsCompleted)
                {
                    Assert.Equal(1, await WaitingProjections());
                    await Task.Delay(20, timeout.Token);
                }
                await independent;
                Assert.True(await HasReceipt(unrelated));
                Assert.False(await HasReceipt(cited));
                Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM read_model.projected_identity WHERE source = 'independant'"));
            }
            finally
            {
                await held.RollbackAsync();
                await Task.WhenAll(dependent, independent);
            }

            Assert.True(await HasReceipt(cited));
            Assert.True(await HasReceipt(citation));
            Assert.Equal([("registre", "rapport", "confirmed")], await Links());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'"));

            async Task<ObservationBatchAccepted> Accept(ObservationSnapshot input)
            {
                var accepted = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", accepted.Outcome);
                return ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision);
            }

            Task<int> WaitingProjections() => db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event = 'advisory'
                  AND @pid = ANY(pg_blocking_pids(pid))
                """, new { pid = blocker.ProcessID }, cancellationToken: timeout.Token));

            Task<bool> HasReceipt(ObservationBatchAccepted batch) => db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM events.consumer_receipts
                               WHERE consumer_name = 'canonical_identity' AND event_id = @EventId)
                """, new { batch.EventId });

            Task<IEnumerable<(string, string, string)>> Links() => db.QueryAsync<(string, string, string)>("""
                SELECT claimant.source, subject.source, c.state FROM knowledge.identity_candidate c
                JOIN knowledge.identity claimant ON claimant.id = c.claimant_id
                JOIN knowledge.identity subject ON subject.id = c.subject_id
                WHERE c.method = 'named_document_citation'
                """);
        });

    [PostgreSqlFact]
    public Task ALateCitationSeesTheConcurrentWithdrawalOfACompetingAnchor() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = new ActIdentifier("autorite", "42", new DateOnly(2024, 1, 15));
            var later = new ActIdentifier("commission", "7", new DateOnly(2024, 3, 10));
            foreach (var input in new[]
            {
                Publication("registre", 'a', new NamedAct(earlier, "subject", [])),
                Publication("rapport", 'b', new NamedAct(later, "subject", [earlier]), identified: true),
                Publication("annuaire", 'c', null, identified: true)
            })
                await projection.ProjectAsync(await Accept(input), default);
            Assert.Equal(["ambiguous"], await States());

            var next = await Accept(Publication("commission", 'd',
                new NamedAct(later with { Number = "8" }, "subject", [earlier])));
            await using var blocker = await dataSource.OpenConnectionAsync();
            await using var held = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync("""
                SELECT pg_advisory_xact_lock(hashtextextended(jsonb_build_array(@actId::text, 'subject'::text)::text, 513247))
                """, new { actId = earlier.Key }, held);

            var withdrawal = store.WithdrawAsync("annuaire", "observation", "person", default);
            Task delivery = Task.CompletedTask;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await WaitForWriters(1);
                delivery = projection.ProjectAsync(next, default);
                await WaitForWriters(2);
                Assert.Equal(["ambiguous"], await States());
            }
            finally
            {
                await held.RollbackAsync();
                await Task.WhenAll(withdrawal, delivery);
            }

            Assert.Equal(["confirmed", "confirmed"], await States());
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM events.consumer_receipts
                WHERE consumer_name = 'canonical_identity' AND event_id = @EventId
                """, new { next.EventId }));

            async Task WaitForWriters(int count)
            {
                while (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT count(*) FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    """, cancellationToken: timeout.Token)) < count)
                    await Task.Delay(20, timeout.Token);
            }

            Task<IEnumerable<string>> States() => db.QueryAsync<string>("""
                SELECT state FROM knowledge.identity_candidate WHERE method = 'named_document_citation'
                """);

            async Task<ObservationBatchAccepted> Accept(ObservationSnapshot input)
            {
                var accepted = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", accepted.Outcome);
                return ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision);
            }
        });
}
