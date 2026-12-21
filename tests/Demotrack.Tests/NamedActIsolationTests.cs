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
    public Task ARegistrationPublicationSeesTheConcurrentlyAcceptedFirstHolder() =>
        CheckRegistrationPublicationAsync(registrationFirst: true);

    [PostgreSqlFact]
    public Task AFirstHolderPublicationSeesTheConcurrentlyAcceptedRegistration() =>
        CheckRegistrationPublicationAsync(registrationFirst: false);

    private static Task CheckRegistrationPublicationAsync(bool registrationFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = new ActIdentifier("autorite", "42", new DateOnly(2024, 1, 15));
            var later = new ActIdentifier("commission", "7", new DateOnly(2024, 3, 10));
            var holder = Publication("titulaire", 'a', new NamedAct(earlier, "subject", [], RequiresRegistration: true));
            var catalogue = Catalogue("registre", 'b', earlier);
            var unrelated = Catalogue("autre-registre", 'c', earlier with { Authority = "tiers" });
            var report = await Accept(Publication("rapport", 'd', new NamedAct(later, "subject", [earlier])));
            await projection.ProjectAsync(report, default, deliveryGeneration: 0);
            Assert.Empty(await Links());

            var first = await Accept(registrationFirst ? catalogue : holder);
            var independent = await Accept(unrelated);
            const long pauseKey = 123456789;
            // Pause only this receipt, after RefreshAsync has evaluated its dependencies.
            await db.ExecuteAsync($"""
                CREATE FUNCTION pause_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock({pauseKey});
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER pause_projection BEFORE INSERT ON events.consumer_receipts
                FOR EACH ROW WHEN (NEW.consumer_name = 'canonical_identity' AND NEW.event_id = '{first.EventId}'::uuid)
                EXECUTE FUNCTION pause_receipt();
                """);
            await using var blocker = await dataSource.OpenConnectionAsync();
            await using var held = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync("SELECT pg_advisory_xact_lock(@pauseKey)", new { pauseKey }, held);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var firstDelivery = projection.ProjectAsync(first, timeout.Token, deliveryGeneration: 0);
            Task independentDelivery = Task.CompletedTask;
            Task secondDelivery = Task.CompletedTask;
            try
            {
                int firstPid;
                while ((firstPid = await WaitingFor(blocker.ProcessID)) == 0)
                {
                    Assert.False(firstDelivery.IsCompleted, "Expected the first projection to reach its receipt.");
                    await Task.Delay(20, timeout.Token);
                }

                Assert.Empty(await Links());
                Assert.False(await HasReceipt(first));

                // A catalogue of an unrelated act must complete even while the receipt is paused.
                independentDelivery = projection.ProjectAsync(independent, timeout.Token, deliveryGeneration: 0);
                await independentDelivery.WaitAsync(timeout.Token);
                Assert.True(await HasReceipt(independent));

                // Accept the second act only now: it was absent from the first selection.
                var second = await Accept(registrationFirst ? holder : catalogue);
                secondDelivery = projection.ProjectAsync(second, timeout.Token, deliveryGeneration: 0);
                // Allow either a completed delivery or a real wait for the first transaction.
                // Releasing before either outcome would miss the race on the original code.
                while (!secondDelivery.IsCompleted && await WaitingFor(firstPid) == 0)
                    await Task.Delay(20, timeout.Token);
            }
            finally
            {
                await held.RollbackAsync();
                await Task.WhenAll(firstDelivery, independentDelivery, secondDelivery);
            }

            Assert.Equal(4, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM events.consumer_receipts
                WHERE consumer_name = 'canonical_identity' AND applied_projection_generation = 0
                """));
            var claim = await db.QuerySingleAsync<long>("""
                SELECT observation_id FROM ingestion.named_act a JOIN ingestion.batch b ON b.id = a.batch_id
                WHERE b.source = 'titulaire'
                """);
            var decision = await db.QuerySingleAsync<long>("""
                SELECT observation_id FROM ingestion.named_act a JOIN ingestion.batch b ON b.id = a.batch_id
                WHERE b.source = 'rapport'
                """);
            Assert.Equal([("titulaire", "rapport", "confirmed", earlier.Key, claim, decision)], await Links());
            Assert.Equal([(earlier.Key, claim, decision)], await Visible());

            await store.WithdrawAsync(catalogue.Source, "document", catalogue.Document.ExternalId, default);
            Assert.Equal([("titulaire", "rapport", "superseded", earlier.Key, claim, decision)], await Links());
            Assert.Empty(await Visible());

            ObservationSnapshot Catalogue(string source, char digest, ActIdentifier act)
            {
                var input = Publication(source, digest, null);
                var url = holder.Document.Url;
                var evidence = new ObservationEvidence("avis", "page 1", "official_record", act.IssuedOn, [url]);
                return input with
                {
                    Observations = [new EthicsOpinionObservation(evidence, act.Number, act.IssuedOn,
                        "mobilite", null, url, null, null) { Registration = new ActRegistration(act, url) }]
                };
            }

            async Task<ObservationBatchAccepted> Accept(ObservationSnapshot input)
            {
                var accepted = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", accepted.Outcome);
                return ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision);
            }

            Task<int> WaitingFor(int pid) => db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT coalesce(min(pid), 0) FROM pg_stat_activity
                WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid))
                """, new { pid }, cancellationToken: timeout.Token));

            Task<bool> HasReceipt(ObservationBatchAccepted batch) => db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM events.consumer_receipts
                               WHERE consumer_name = 'canonical_identity' AND event_id = @EventId)
                """, new { batch.EventId });

            Task<IEnumerable<(string, string, string, string, long, long)>> Links() =>
                db.QueryAsync<(string, string, string, string, long, long)>("""
                    SELECT claimant.source, subject.source, c.state, c.reference_id, c.claim_observation_id, c.decision_observation_id
                    FROM knowledge.identity_candidate c
                    JOIN knowledge.identity claimant ON claimant.id = c.claimant_id
                    JOIN knowledge.identity subject ON subject.id = c.subject_id
                    WHERE c.method = 'named_document_citation'
                    """);

            Task<IEnumerable<(string, long, long)>> Visible() => db.QueryAsync<(string, long, long)>("""
                SELECT reference_id, canonical_observation_id, alias_observation_id FROM read_model.cited_identity
                WHERE method = 'named_document_citation'
                """);
        });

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
                Publication("rapport", 'b', new NamedAct(later, "subject", [earlier]), registration: new PersonRegistration("annuaire", "88", IsPrimary: false)),
                Publication("annuaire", 'c', null, registration: new PersonRegistration("annuaire", "88", IsPrimary: true))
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
