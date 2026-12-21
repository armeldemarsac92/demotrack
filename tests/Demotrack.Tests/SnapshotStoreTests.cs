using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class SnapshotStoreTests
{
    [PostgreSqlFact]
    public Task EditionAndEventCommitOnceAndRollBackTogetherIfTheOutboxRejectsTheNextEdition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var store = new SnapshotStore(dataSource);
            var first = Edition(1, 'a', "piece-1");
            var accepted = await store.AcceptAsync(first, token);
            Assert.Equal("accepted", accepted.Outcome);
            Assert.Equal(1, accepted.Revision);
            Assert.Equal(3, accepted.Observations);
            var expected = ObservationBatchAccepted.Create(accepted.BatchId!.Value, first.Source, 1);
            var replay = await store.AcceptAsync(first, token);
            Assert.Equal("unchanged", replay.Outcome);
            Assert.Equal(accepted.BatchId, replay.BatchId);

            Assert.Equal("Direction", await db.QuerySingleAsync<string>("""
                SELECT office.title FROM ingestion.position_observation AS office
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id)
                    = (office.batch_id, office.person_key)
                JOIN ingestion.organization_observation AS org ON (org.batch_id, org.source_entity_id)
                    = (office.batch_id, office.organization_key)
                WHERE office.batch_id = @BatchId AND person.family_name = 'Exemple' AND org.display_name = 'Service'
                """, new { accepted.BatchId }));

            var next = Edition(2, 'b', "piece-2");
            var position = Assert.IsType<PositionObservation>(next.Observations[^1]);
            var duplicate = position with { Evidence = position.Evidence with { SourceRecordId = "removed" } };
            await db.ExecuteAsync("INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES ('directory', 'observation', 'removed')");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.AcceptAsync(next with { Observations = [.. next.Observations, duplicate] }, token));

            // Force a failure at the last write, after inserting the new observations and journal entry.
            await db.ExecuteAsync("ALTER TABLE events.outbox ADD CONSTRAINT refuse_next CHECK (status <> 'pending') NOT VALID");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => store.AcceptAsync(next, token));
            Assert.Equal("refuse_next", failure.ConstraintName);

            Assert.Equal(1, await db.QuerySingleAsync<long>("SELECT revision FROM ingestion.source WHERE key = 'directory'"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.observation"));
            Assert.Equal(("document", "piece-1"), await db.QuerySingleAsync<(string, string)>(
                "SELECT scope, external_id FROM ingestion.observation_withdrawal_key"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            Assert.Equal(expected, await db.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source",
                       revision AS "Revision", contract_version AS "ContractVersion"
                FROM events.event_journal JOIN events.outbox USING (event_id)
                WHERE status = 'pending' AND event_type = 'observation_batch_accepted'
                """));
        });

    [PostgreSqlFact]
    public Task RebuildAndStartupRecoverOnlyEligibleEventsFromRegisteredSources() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = "fictional-journal";
            const string neighbor = "fictional-journal-neighbor";
            const string completeEdition = """
                b.rejected = 0 AND EXISTS (
                    SELECT FROM ingestion.batch_coverage c
                    WHERE c.batch_id = b.id AND c.kind = 'position' AND c.observed = b.received
                )
                """;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(dataSource)
                .AddSingleton<PostgreSqlMigrator>()
                .AddSingleton<PostgreSqlOutbox>()
                .AddSingleton<JournalRecovery>()
                .AddSingleton(new JournalSource(source, completeEdition))
                .AddSingleton(new JournalSource(neighbor, completeEdition))
                .BuildServiceProvider();
            var outbox = services.GetRequiredService<PostgreSqlOutbox>();
            var recovery = services.GetRequiredService<JournalRecovery>();

            async Task<ObservationBatchAccepted> AcceptEditionAsync(string producer, string documentKey, int day, char digest)
            {
                var edition = Edition(day, digest);
                var result = await store.AcceptAsync(edition with
                {
                    Source = producer,
                    Document = edition.Document with { ExternalId = documentKey, Url = $"https://example.test/{documentKey}" }
                }, default);
                Assert.Equal("accepted", result.Outcome);
                return ObservationBatchAccepted.Create(result.BatchId!.Value, producer, result.Revision);
            }

            Task<IEnumerable<ObservationBatchAccepted>> JournalAsync() => db.QueryAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source",
                       revision AS "Revision", contract_version AS "ContractVersion"
                FROM events.event_journal ORDER BY source, revision
                """);

            var withdrawn = await AcceptEditionAsync(source, "withdrawn", 1, 'a');
            var incomplete = await AcceptEditionAsync(source, "incomplete", 2, 'b');
            var expected = await AcceptEditionAsync(source, "complete", 3, 'c');
            var separate = await AcceptEditionAsync(neighbor, "complete", 1, 'a');
            await store.WithdrawAsync(source, "document", "https://example.test/withdrawn", default);
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE ingestion.batch_coverage SET observed = 0 WHERE batch_id = @ImportId AND kind = 'position'
                """, new { incomplete.ImportId }));

            // Simulate legacy editions accepted before the journal existed, before any delivery or receipt.
            async Task ForgetAsync(params Guid[] eventIds)
            {
                Assert.Equal(eventIds.Length, await db.ExecuteAsync("DELETE FROM events.outbox WHERE event_id = ANY(@eventIds)", new { eventIds }));
                Assert.Equal(eventIds.Length, await db.ExecuteAsync("DELETE FROM events.event_journal WHERE event_id = ANY(@eventIds)", new { eventIds }));
            }

            await ForgetAsync(expected.EventId, separate.EventId, withdrawn.EventId, incomplete.EventId);

            Assert.Equal(0, await CanonicalHost.RunCommandAsync(["rebuild", source], services, default));
            Assert.Equal(expected, Assert.Single(await JournalAsync()));
            var claim = Assert.IsType<OutboxClaim>(await outbox.ClaimAsync(default));
            Assert.Equal(expected.EventId, claim.EventId);
            Assert.Equal(ObservationBatchAccepted.EventType, claim.EventType);
            await projection.ProjectAsync(expected, default, claim.ProjectionGeneration);
            Assert.Equal("published", await outbox.SettleAsync(claim, null, retryable: false, default));

            var counts = await Task.WhenAll(recovery.RecoverAsync(neighbor, default), recovery.RecoverAsync(neighbor, default));
            Assert.Equal([0, 1], counts.Order());
            Assert.Equal(new[] { expected, separate }, await JournalAsync());

            await ForgetAsync(separate.EventId);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await recovery.StartAsync(startup.Token);
            await Assert.IsAssignableFrom<Task>(recovery.ExecuteTask).WaitAsync(startup.Token);
            await recovery.StopAsync(startup.Token);

            Assert.Equal(new[] { expected, separate }, await JournalAsync());
            Assert.Equal((expected.EventId, claim.ProjectionGeneration), await db.QuerySingleAsync<(Guid, long)>("""
                SELECT event_id, applied_projection_generation FROM events.consumer_receipts
                """));
            Assert.Equal(separate.EventId, (await outbox.ClaimAsync(default))?.EventId);
            Assert.Null(await outbox.ClaimAsync(default));
            await AssertReplayAsync(db, projection, source);
        });

    [PostgreSqlFact]
    public Task StartupRecoversAnotherSourceAndCanStopWhileOneSourceIsLocked() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string locked = "fictional-journal-locked";
            const string neighbor = "fictional-journal-neighbor";
            var store = new SnapshotStore(dataSource);
            Assert.Equal("accepted", (await store.AcceptAsync(Edition(1, 'a') with { Source = locked }, default)).Outcome);
            Assert.Equal("accepted", (await store.AcceptAsync(Edition(1, 'a') with { Source = neighbor }, default)).Outcome);
            Assert.Equal(2, await db.ExecuteAsync("DELETE FROM events.outbox"));
            Assert.Equal(2, await db.ExecuteAsync("DELETE FROM events.event_journal"));

            using var recovery = new JournalRecovery(dataSource,
                [new JournalSource(locked, "true"), new JournalSource(neighbor, "true")], NullLogger<JournalRecovery>.Instance);
            await using var busy = await db.BeginTransactionAsync();
            Assert.True(await db.ExecuteScalarAsync<bool>(
                "SELECT true FROM ingestion.source WHERE key = @locked FOR NO KEY UPDATE", new { locked }, busy));

            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await recovery.StartAsync(startup.Token);
            var execution = Assert.IsAssignableFrom<Task>(recovery.ExecuteTask);
            try
            {
                while (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS (SELECT FROM events.event_journal WHERE source = @neighbor)
                    """, new { neighbor }, busy, cancellationToken: startup.Token)))
                {
                    Assert.False(execution.IsCompleted);
                    await Task.Delay(TimeSpan.FromMilliseconds(50), startup.Token);
                }

                Assert.False(execution.IsCompleted);
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await recovery.StopAsync(shutdown.Token);
            }

            Assert.True(execution.IsCompletedSuccessfully || execution.IsCanceled);
            Assert.Equal(neighbor, await db.QuerySingleAsync<string>("SELECT source FROM events.event_journal", transaction: busy));
        });

    [PostgreSqlFact]
    public Task StartupSkipsSourceWithInvalidFilterDataAndExplicitRecoveryRestoresItsEvent() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string invalid = "fictional-journal-invalid";
            const string neighbor = "fictional-journal-neighbor";
            var store = new SnapshotStore(dataSource);
            Assert.Equal("accepted", (await store.AcceptAsync(Edition(1, 'a') with { Source = invalid }, default)).Outcome);
            Assert.Equal("accepted", (await store.AcceptAsync(Edition(1, 'a') with { Source = neighbor }, default)).Outcome);
            Assert.Equal(2, await db.ExecuteAsync("DELETE FROM events.outbox"));
            Assert.Equal(2, await db.ExecuteAsync("DELETE FROM events.event_journal"));

            var invalidFilter = new JournalSource(invalid, "d.version::integer > 0");
            var neighborFilter = new JournalSource(neighbor, "true");
            using var recovery = new JournalRecovery(dataSource, [invalidFilter, neighborFilter], NullLogger<JournalRecovery>.Instance);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await recovery.StartAsync(startup.Token);
            await Assert.IsAssignableFrom<Task>(recovery.ExecuteTask).WaitAsync(startup.Token);
            await recovery.StopAsync(startup.Token);

            Assert.Equal(neighbor, await db.QuerySingleAsync<string>("SELECT source FROM events.event_journal"));

            var error = await Assert.ThrowsAsync<PostgresException>(() => recovery.RecoverAsync(invalid, default));
            Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, error.SqlState);
            var correctedFilter = invalidFilter with { Criteria = "d.version = 'edition-1'" };
            using var corrected = new JournalRecovery(dataSource, [correctedFilter, neighborFilter], NullLogger<JournalRecovery>.Instance);
            Assert.Equal(1, await corrected.RecoverAsync(invalid, default));
            Assert.Equal(new[] { invalid, neighbor },
                await db.QueryAsync<string>("SELECT source FROM events.event_journal ORDER BY source"));
        });

    [PostgreSqlFact]
    public Task EmptySupplementCommitsOnceAndRequiresAnAvailableOriginal() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = "fictional-bulletin";
            const string supplementScope = "index";
            var store = new SnapshotStore(dataSource);
            var original = Edition(1, 'a') with { Source = source, Overlapping = true };
            var initial = await store.AcceptAsync(original, default, scope: "bulletin");
            Assert.Equal("accepted", initial.Outcome);

            var empty = original with
            {
                Document = original.Document with { Version = "indexed" },
                Observations = [],
                Received = 0,
                MinimumCoverage = new Dictionary<string, int>()
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(empty with { Overlapping = false }, default));

            var supplement = empty with { SupplementOf = initial.BatchId };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(supplement, default, scope: "bulletin"));
            foreach (var invalid in new[]
            {
                supplement with { SupplementOf = Guid.Empty },
                supplement with { Document = supplement.Document with { Sha256 = new string('b', 64) } },
                supplement with { Document = supplement.Document with { License = "Other" } },
                supplement with { Document = supplement.Document with { Url = "https://example.test/other" } },
                supplement with { Rejected = 1 },
                supplement with { MinimumCoverage = original.MinimumCoverage }
            })
                await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(invalid, default, scope: supplementScope));

            var concurrent = await Task.WhenAll(store.AcceptAsync(supplement, default, scope: supplementScope),
                store.AcceptAsync(supplement, default, scope: supplementScope));
            var accepted = Assert.Single(concurrent, result => result.Outcome == "accepted");
            Assert.Equal(0, accepted.Observations);
            Assert.Equal(initial.Revision + 1, accepted.Revision);
            var unchanged = accepted with { Outcome = "unchanged" };
            Assert.Equal(unchanged, Assert.Single(concurrent, result => result.Outcome == "unchanged"));
            Assert.Equal(unchanged, await store.AcceptAsync(supplement, default, scope: supplementScope));
            Assert.Equal(original.Observations.Count, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM ingestion.public_observation WHERE batch_id = @BatchId", new { initial.BatchId }));

            await store.WithdrawAsync(source, "document", original.Document.Url, default);
            Assert.Equal("withdrawn", (await store.AcceptAsync(supplement, default, scope: supplementScope)).Outcome);
            var next = supplement with { Document = supplement.Document with { Version = "reindexed" } };
            Assert.Equal("withdrawn", (await store.AcceptAsync(next, default, scope: "index-revision")).Outcome);

            var batchIds = new[] { initial.BatchId!.Value, accepted.BatchId!.Value };
            Assert.Equal(batchIds, await db.QueryAsync<Guid>(
                "SELECT id FROM ingestion.batch WHERE source = @source ORDER BY revision", new { source }));
            Assert.Equal(batchIds, await db.QueryAsync<Guid>("""
                SELECT import_id FROM events.event_journal JOIN events.outbox USING (event_id)
                WHERE source = @source AND event_type = 'observation_batch_accepted' ORDER BY revision
                """, new { source }));
        });

    [PostgreSqlFact]
    public Task HistoricalDocumentAliasesWithdrawAnEditionAndItsSupplement() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string alias = "old-bulletin-reference";
            var store = new SnapshotStore(dataSource);
            var edition = Edition(1, 'a');
            var original = edition with
            {
                Overlapping = true,
                Document = edition.Document with { WithdrawalAliases = [alias] }
            };
            var accepted = await store.AcceptAsync(original, default, scope: "bulletin");
            var supplement = original with
            {
                Document = original.Document with { Version = "indexed" },
                SupplementOf = accepted.BatchId
            };
            var missingAlias = supplement with { Document = supplement.Document with { WithdrawalAliases = [] } };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(missingAlias, default, scope: "index"));
            var indexed = await store.AcceptAsync(supplement, default, scope: "index");
            Assert.Equal("accepted", indexed.Outcome);

            var independent = Edition(2, 'b') with { Overlapping = true };
            var separate = await store.AcceptAsync(independent, default, scope: "independent");
            Assert.Equal("accepted", separate.Outcome);

            Task<IEnumerable<Guid>> PublicBatches() => db.QueryAsync<Guid>("""
                SELECT id FROM ingestion.batch AS batch WHERE source = @source
                  AND EXISTS (SELECT FROM ingestion.public_observation WHERE batch_id = batch.id)
                ORDER BY revision
                """, new { original.Source });
            Assert.Equal(new[] { accepted.BatchId!.Value, indexed.BatchId!.Value, separate.BatchId!.Value }, await PublicBatches());

            await store.WithdrawAsync(original.Source, "document", alias, default);
            var newReading = original with { Document = original.Document with { Version = "revised" } };
            Assert.Equal("withdrawn", (await store.AcceptAsync(newReading, default, scope: "revised")).Outcome);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(
                original with { Document = edition.Document }, default, scope: "bulletin"));

            Assert.Equal("withdrawn", (await store.AcceptAsync(original, default, scope: "bulletin")).Outcome);
            Assert.Equal("withdrawn", (await store.AcceptAsync(supplement, default, scope: "index")).Outcome);
            Assert.Equal(new[] { separate.BatchId!.Value }, await PublicBatches());
        });

    [PostgreSqlFact]
    public async Task OfficialHolderProofsKeepIndependentReferencesThroughCorrectionAndWithdrawal()
    {
        await Check(false);
        await Check(true);

        static Task Check(bool reverse) => WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var published = new DateOnly(2026, 1, 6);
            var signed = new OfficialDecisionCitation("acte-12", published.AddDays(-5), "§ 1");
            var retained = new OfficialDecisionCitation("acte-18", published.AddDays(-4), "§ 2");
            var evidence = new ObservationEvidence("attestation-7", "§ 7", "official_record", published,
                ["https://example.test/marees"], DocumentAliases: ["acte-42", "section-7"]);
            var first = new OfficialHolderAttestationObservation(evidence, "registre-marees", "acte-42", "section-7",
                "Alix Exemple", "Direction des marées", published.AddDays(-1), "Attestation de signature",
                "La direction confirme les décisions citées.", "Signé Alix Exemple", "signature", "annexe", [signed, retained]);
            var other = first with
            {
                Evidence = evidence with { References = ["https://example.test/caps"] },
                IdentifierAuthority = "registre-caps",
                PersonName = "Morgan Exemple",
                AuthorityRole = "Direction des caps",
                SignatureExcerpt = "Signé Morgan Exemple",
                Citations = [signed with { SignedAt = published.AddDays(-3) }]
            };

            async Task<int> Publish(string source, int day, char digest, params OfficialHolderAttestationObservation[] proofs)
            {
                var document = Edition(day, digest).Document with { ExternalId = $"bulletin-{day}", Producer = source };
                var input = new ObservationSnapshot(source, document, proofs, proofs.Length, 0, new Dictionary<string, int>())
                {
                    Overlapping = true,
                    ChangedDocuments = proofs.Select(p => p.TextId).ToHashSet()
                };
                var result = await store.AcceptAsync(input, default, scope: document.Version);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
                return result.Observations;
            }

            Task<IEnumerable<(string, string, string)>> References() => db.QueryAsync<(string, string, string)>("""
                SELECT p.identifier_authority, cited->>'textId', cited->>'signedAt'
                FROM ingestion.holder_evidence p JOIN ingestion.public_observation o ON o.id = p.observation_id
                JOIN ingestion.batch b ON b.id = p.batch_id
                JOIN knowledge.published_revision s ON (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision)
                CROSS JOIN LATERAL jsonb_array_elements(p.citations) AS cited
                WHERE s.visible ORDER BY 1, 2, 3
                """);

            if (reverse)
                await Publish("caps", 11, 'b', other);
            await Publish("marees", 10, 'a', first);
            if (!reverse)
                await Publish("caps", 11, 'b', other);

            var independent = (other.IdentifierAuthority, signed.TextId, "2026-01-03");
            var unchanged = (first.IdentifierAuthority, retained.TextId, "2026-01-02");
            var initial = new[] { independent, (first.IdentifierAuthority, signed.TextId, "2026-01-01"), unchanged };
            Assert.Equal(initial, await References());
            await Publish("marees", 12, 'c');
            Assert.Equal(initial, await References());

            var correction = signed with { SignedAt = published.AddDays(-2) };
            await Publish("marees", 13, 'd', first with { AuthorityRole = "DIRECTION   DES MARÉES", Citations = [correction] });
            Assert.Equal([independent, (first.IdentifierAuthority, signed.TextId, "2026-01-04"), unchanged], await References());
            await store.WithdrawAsync("marees", "document", "bulletin-13", default);
            Assert.Equal([independent, unchanged], await References());
            await store.WithdrawAsync("marees", "document", first.ArticleId, default);
            Assert.Equal(independent, Assert.Single(await References()));
            var reissued = first with { Evidence = evidence with { DocumentAliases = null } };
            Assert.Equal(0, await Publish("marees", 14, 'e', reissued));
            Assert.True(await projection.RebuildAsync("marees", default));
            Assert.Equal(independent, Assert.Single(await References()));
        });
    }

    [PostgreSqlFact]
    public async Task OfficialHolderLinkSurvivesUntilItsLastIndependentAttestationIsWithdrawn()
    {
        await Check(false);
        await Check(true);

        static Task Check(bool attestationFirst) => WithDatabase(async (dataSource, db) =>
        {
            const string authority = "registre-fictif", act = "acte-12", holder = "Alix Casfictif";
            const string eastern = "Ministre auprès de la direction de l’Est", western = "Ministre auprès de la direction de l’Ouest";
            const string combined = "Ministre auprès de la direction de l’Est et auprès de la direction de l’Ouest";
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var signed = new DateOnly(2026, 1, 5);
            var east = Appointment("est", 'a', eastern);
            var west = Appointment("ouest", 'b', western);
            const string variant = "Ministre auprès de la direction de l’Est, et auprès de la direction de l’Ouest";
            const string concise = "Ministre auprès de la direction de l’Est et de la direction de l’Ouest";
            var first = Attestation("est", 10, 'c', [eastern, western], role: attestationFirst ? variant : concise);
            var equivalent = Attestation("est", 11, 'f', [western, eastern]) with { Source = "tiers" };
            if (attestationFirst)
            {
                await Publish(first);
                // A scoped capture without publication rights must not corroborate two people.
                await Publish(east with { Source = "capture-est", Overlapping = false });
                await Publish(west with { Source = "capture-ouest", Overlapping = false });
                Assert.Empty(await Links());
            }
            await Publish(east);
            Assert.Empty(await Links());
            await Publish(west);
            if (!attestationFirst)
            {
                Assert.Empty(await Links());
                var cited = await db.QuerySingleAsync<string>("""
                    SELECT source FROM knowledge.identity WHERE kind = 'person' ORDER BY id DESC LIMIT 1
                    """);
                var actId = Previous(cited);
                var previous = new PersonObservation(new("avis", "page 1", "official_record", actId.IssuedOn, []),
                    "titulaire", "", holder, NamedAct: new(actId, "subject", []));
                await Publish(new ObservationSnapshot("commission", Edition(2, 'b').Document, [previous], 1, 0,
                    new Dictionary<string, int>())
                { Overlapping = true });
                Assert.Equal("confirmed", await CitationState());
                await Publish(first);
                Assert.Equal("ambiguous", await CitationState());
                await store.WithdrawAsync("commission", "observation", "avis", default);
                Assert.Equal("superseded", await CitationState());
            }

            var (canonical, alias) = Assert.Single(await Links());
            Assert.Equal(alias, await db.QuerySingleAsync<Guid>("SELECT alias_id FROM read_model.directory_alias_candidate"));
            Assert.Equal(canonical, await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.search_alias"));
            var partial = Attestation("est", 11, '9', null);
            await Publish(attestationFirst ? partial : partial with { Source = "incomplet" });
            Assert.Equal((canonical, alias), Assert.Single(await Links()));
            await Publish(equivalent);
            Assert.Equal((canonical, alias), Assert.Single(await Links()));
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.holder_statement"));
            var contradiction = (attestationFirst
                ? Attestation("est", 12, 'e', null, "Eli Exemple")
                : Attestation("est", 12, 'e', [eastern, "Ministre auprès de la direction du Nord"],
                    role: "Portefeuilles Est et Nord")) with
            { Source = "autre" };
            await Publish(contradiction);
            Assert.Empty(await Links());
            await store.WithdrawAsync(contradiction.Source, "document", contradiction.Document.ExternalId, default);
            Assert.Equal((canonical, alias), Assert.Single(await Links()));
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var firstProof = await Proof(canonical);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(firstProof)).StatusCode);
            var second = equivalent;
            if (!attestationFirst)
            {
                await store.WithdrawAsync(equivalent.Source, "document", equivalent.Document.ExternalId, default);
                Assert.Equal((canonical, alias), Assert.Single(await Links()));
                second = Attestation("ouest", 11, 'd', [eastern, western]);
                await Publish(second);
            }
            await store.WithdrawAsync(first.Source, "document", first.Document.ExternalId, default);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(firstProof)).StatusCode);
            var survivor = await Proof(alias);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(survivor)).StatusCode);
            await store.WithdrawAsync(second.Source, "document", second.Document.ExternalId, default);
            Assert.Empty(await Links());
            Assert.True(await projection.RebuildAsync(east.Source, default));
            Assert.Empty(await Links());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(survivor)).StatusCode);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.nominal_decision WHERE read_model.observation_is_published(observation_id)"));

            ActIdentifier Previous(string side) => new(authority, side, new DateOnly(2026, 1, 2));
            Task<string> CitationState() => db.QuerySingleAsync<string>(
                "SELECT state FROM knowledge.identity_candidate WHERE method = 'named_document_citation'");

            ObservationSnapshot Appointment(string side, char digest, string role)
            {
                var document = Edition(6, digest).Document with { ExternalId = $"nomination-{side}" };
                var evidence = new ObservationEvidence(side, "article 1", "official_decision", document.PublishedOn, [document.Url]);
                var subject = new NamedAct(new(authority, "acte-" + side, document.PublishedOn!.Value), "subject", [Previous(side)]);
                return new(side, document, [
                    new PersonObservation(evidence with { AssertionKind = "official_record", References = [Previous(side).Key] },
                        "titulaire", "", holder, NamedAct: attestationFirst ? null : subject),
                    new NominalDecisionObservation(evidence with { ExternalId = "nomination" }, "titulaire", "nomination", act, "section-1",
                        "Décision", $"{holder} est nommée {role}.", document.PublishedOn!.Value, signed,
                        ExtractedRoleTitle: role, IdentifierAuthority: authority)
                ], 2, 0, new Dictionary<string, int>())
                { Overlapping = true };
            }

            ObservationSnapshot Attestation(string producer, int day, char digest, string[]? offices,
                string name = holder, string role = combined)
            {
                var key = $"confirmation-{producer}";
                var document = Edition(day, digest).Document with { ExternalId = $"{key}-{day}" };
                var evidence = new ObservationEvidence(key, "article 2", "official_record", document.PublishedOn, [document.Url]);
                return new(producer, document, [
                    new OfficialHolderAttestationObservation(evidence, authority, key, key + "-2", name, role, signed.AddDays(2),
                        "Attributions", $"{name}, {role}.", $"{role}, {name}", "signature", "annexe",
                        [new(act, signed, "visa")], offices)
                ], 1, 0, new Dictionary<string, int>())
                { Overlapping = true };
            }

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default, scope: input.Document.ExternalId);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }

            Task<IEnumerable<(Guid, Guid)>> Links() => db.QueryAsync<(Guid, Guid)>(
                "SELECT canonical_id, alias_id FROM read_model.current_person_link");

            async Task<string> Proof(Guid person)
            {
                var profile = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/identity");
                Assert.Equal(new[] { canonical, alias }.Order(),
                    profile.GetProperty("identities").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).Order());
                var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{person}/verified-identity");
                var identities = legacy.GetProperty("identities").EnumerateArray().ToArray();
                Assert.Equal(["est", "ouest"], identities.Select(row => row.GetProperty("source").GetString()).Order());
                Assert.All(identities, row => Assert.Equal("titulaire", row.GetProperty("id").GetString()));
                var link = Assert.Single(profile.GetProperty("links").EnumerateArray());
                Assert.Equal("official_holder_attestation", link.GetProperty("method").GetString());
                Assert.Equal(act, link.GetProperty("referenceId").GetString());
                Assert.Equal(["appointment", "appointment", "official_holder_attestation"],
                    link.GetProperty("documentaryProofs").EnumerateArray().Select(p => p.GetProperty("kind").GetString()));
                return "/api/canonical/sources/" + link.GetProperty("sources")[2].GetProperty("id").GetString();
            }
        });
    }

    [PostgreSqlFact]
    public Task AReceiptWithAnotherWithdrawalUrlCannotStandInForTheSupplement() =>
        WithDatabase(async (dataSource, _) =>
        {
            var store = new SnapshotStore(dataSource);
            var original = Edition(1, 'a') with { Overlapping = true };
            var initial = await store.AcceptAsync(original, default, scope: "bulletin");
            var separate = original with
            {
                Document = original.Document with { Version = "indexed", Url = "https://example.test/other" }
            };
            Assert.Equal("accepted", (await store.AcceptAsync(separate, default, scope: "index")).Outcome);
            var supplement = separate with
            {
                Document = separate.Document with { Url = original.Document.Url },
                SupplementOf = initial.BatchId
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(supplement, default, scope: "index"));
        });

    [PostgreSqlFact]
    public Task DeliveryCommitsOneProjectionWithItsReceiptAndIgnoresSupersededEditions() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var outbox = new PostgreSqlOutbox(dataSource);
            var previous = await store.AcceptAsync(Edition(1, 'a'), token);
            var late = ObservationBatchAccepted.Create(previous.BatchId!.Value, "directory", 1);
            Assert.Equal(late.EventId, (await outbox.ClaimAsync(token))!.EventId);
            var current = await store.AcceptAsync(Edition(2, 'b'), token);
            var message = ObservationBatchAccepted.Create(current.BatchId!.Value, "directory", 2);

            await db.ExecuteAsync("ALTER TABLE events.consumer_receipts ADD CONSTRAINT refuse_receipt CHECK (false)");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => projection.ProjectAsync(message, token, 0));
            Assert.Equal("refuse_receipt", failure.ConstraintName);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.source_projection"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
            await db.ExecuteAsync("ALTER TABLE events.consumer_receipts DROP CONSTRAINT refuse_receipt");

            // A newer edition is being projected. The older receipt needs no exclusive access to the source.
            await using (var busy = await db.BeginTransactionAsync(token))
            {
                await db.ExecuteAsync("SELECT FROM ingestion.source WHERE key = 'directory' FOR NO KEY UPDATE", transaction: busy);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await projection.ProjectAsync(late, deadline.Token, 0);
            }
            Assert.Empty(await db.QueryAsync<long>("SELECT revision FROM read_model.position"));
            Assert.Null(await db.QuerySingleAsync<long?>(
                "SELECT applied_projection_generation FROM events.consumer_receipts WHERE event_id = @EventId", new { late.EventId }));

            await using var services = new ServiceCollection()
                .AddSingleton(projection)
                .AddMassTransitTestHarness(bus => bus.AddConsumer<ObservationBatchConsumer>())
                .BuildServiceProvider();
            var harness = services.GetTestHarness();
            await harness.Start();
            var consumer = harness.GetConsumerHarness<ObservationBatchConsumer>();
            using var relay = new ObservationOutboxRelay(outbox, harness.Bus, NullLogger<ObservationOutboxRelay>.Instance);
            await relay.StartAsync(token);
            Assert.True(await consumer.Consumed.Any<ObservationBatchAccepted>(x => x.Context.Message == message));
            await relay.StopAsync(token);

            // Same journal event, separate transport envelope so both consumptions are observable.
            await harness.Bus.Publish(message, context => context.Headers.Set(ObservationBatchAccepted.GenerationHeader, 1L));
            Assert.True(await consumer.Consumed.Any<ObservationBatchAccepted>(x =>
                x.Context.Message == message && x.Context.Headers.Get<long>(ObservationBatchAccepted.GenerationHeader) == 1));
            await harness.Bus.Publish(late);
            Assert.True(await consumer.Consumed.Any<ObservationBatchAccepted>(x => x.Context.Message == late));
            Assert.Equal(2, await db.QuerySingleAsync<long>("SELECT revision FROM read_model.position"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
            Assert.Equal(0, await db.QuerySingleAsync<long>("""
                SELECT r.applied_projection_generation FROM events.consumer_receipts r
                JOIN events.outbox o USING (event_id)
                JOIN read_model.projected_position p ON p.xmin = r.xmin
                JOIN read_model.graph_edge e ON e.xmin = r.xmin AND e.observation_id = p.observation_id
                WHERE r.event_id = @EventId AND r.consumer_name = @ConsumerName AND o.status = 'published'
                """, new { message.EventId, IdentityProjection.ConsumerName }));
        });

    [PostgreSqlFact]
    public Task AcceptedCorrectionHidesThePriorEditionUntilItsReplacementIsProjected() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var first = await store.AcceptAsync(Edition(1, 'a'), default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(first.BatchId!.Value, "directory", 1), default);
            const string visibleEdge = "SELECT edge_id FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)";
            var edge = await db.QuerySingleAsync<long>(visibleEdge);
            var person = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.identity WHERE kind = 'person'");
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var profile = $"/api/canonical/entities/{person}";
            var roles = $"{profile}/positions";
            var row = Assert.Single((await client.GetFromJsonAsync<JsonElement>(roles)).GetProperty("items").EnumerateArray());
            var proof = "/api/canonical/sources/" + row.GetProperty("sourceReference").GetString();

            var next = await store.AcceptAsync(Edition(2, 'b'), default);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(Edition(1, 'a'), default));
            Assert.Empty(await db.QueryAsync<long>(visibleEdge));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(profile)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(proof)).StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>(roles)).GetProperty("items").EnumerateArray());
            Assert.Empty(await db.QueryAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@person)", new { person }));

            // A newer document in a separate scope does not replace the complete edition.
            await using (var transaction = await db.BeginTransactionAsync())
            {
                var document = await SnapshotStore.AcceptAsync(db, transaction, Edition(3, 'c'), "appendix", null, default);
                Assert.Equal("accepted", document.Outcome);
                await transaction.CommitAsync();
            }
            await projection.ProjectAsync(ObservationBatchAccepted.Create(next.BatchId!.Value, "directory", 2), default);
            Assert.Equal(edge, await db.QuerySingleAsync<long>(visibleEdge));
            Assert.Equal(2, await db.QuerySingleAsync<long>("SELECT revision FROM read_model.graph_edge"));
            Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement>(profile)).GetProperty("revision").GetInt64());
            await AssertReplayAsync(db, projection, "directory");
        });

    [PostgreSqlFact]
    public Task PrivateCaptureKeepsIndependentFactsAndRecordsRestrictionsForAnyProducer() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            const string scope = "primary";
            const string mandateKey = "retired-mandate";
            const string unitKey = "neighboring-unit";
            var collected = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            RegistryObservation Fact(string key, string kind) =>
                new(new ObservationEvidence(key, key, "official_record", null, [], IsPublic: false), kind);
            var unit = Fact(unitKey, "registry_unit");
            var mandate = Fact(mandateKey, "registry_mandate");

            async Task<SnapshotResult> AdmitAsync(ObservationSnapshot snapshot, long? revision,
                PrivateAdmission? admission = null)
            {
                await using var tx = await db.BeginTransactionAsync();
                var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, revision, default,
                    privateAdmission: admission);
                if (result.Outcome == "accepted")
                    await tx.CommitAsync();
                return result;
            }

            foreach (var source in new[] { "fictional-register-a", "fictional-register-b" })
            {
                ObservationSnapshot Edition(string key, int day, char digest, params Observation[] facts) =>
                    new(source, new ObservationDocument(key, "edition", source, "Synthetic registry document",
                        $"https://{source}.example.test/{key}", "Test", collected.AddDays(day), null, new string(digest, 64)),
                        facts, Math.Max(1, facts.Length), 0, new Dictionary<string, int>());
                ObservationBatchAccepted Event(SnapshotResult result) =>
                    ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision);

                var edition = Edition(scope, 0, 'a', unit, mandate);
                await store.WithdrawAsync(source, "observation", mandateKey, default);
                var accepted = await AdmitAsync(edition, null, PrivateAdmission.IndependentFacts);
                Assert.Equal("accepted", accepted.Outcome);
                Assert.Equal(1, accepted.Observations);
                Assert.Equal((unitKey, "restricted"), await db.QuerySingleAsync<(string, string)>("""
                    SELECT external_id, visibility FROM ingestion.observation WHERE batch_id = @BatchId
                    """, new { accepted.BatchId }));
                var original = Event(accepted);
                await projection.ProjectAsync(original, default, 0);

                await store.WithdrawAsync(source, "document", edition.Document.ExternalId, default);
                Assert.Equal("withdrawn", (await AdmitAsync(Edition(scope, 1, 'b', unit, mandate),
                    accepted.Revision, PrivateAdmission.IndependentFacts)).Outcome);
                var review = Edition(scope, 2, 'c') with { ReviewOnly = true };
                Assert.Equal("withdrawn", (await AdmitAsync(review, accepted.Revision)).Outcome);
                await Assert.ThrowsAsync<InvalidDataException>(() => AdmitAsync(review with { Observations = [unit] },
                    accepted.Revision, PrivateAdmission.Restriction));
                var restricted = await AdmitAsync(review, accepted.Revision, PrivateAdmission.Restriction);
                Assert.Equal("accepted", restricted.Outcome);
                Assert.Equal(0, restricted.Observations);

                var stale = await AdmitAsync(Edition("late", 1, 'd', unit), accepted.Revision, PrivateAdmission.IndependentFacts);
                Assert.Equal("superseded", stale.Outcome);

                var restriction = Event(restricted);
                await projection.ProjectAsync(restriction, default, 0);
                await projection.ProjectAsync(original, default, 1);
                await projection.ProjectAsync(restriction, default, 1);
                Assert.True(await projection.RebuildAsync(source, default));
                Assert.Equal(restricted.Revision, await db.QuerySingleAsync<long>("""
                    SELECT revision FROM knowledge.scope_projection WHERE source = @source AND scope = @scope
                    """, new { source, scope }));
                Assert.Empty(await db.QueryAsync<long>("""
                    SELECT proof.id FROM ingestion.public_observation AS proof
                    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
                    WHERE batch.source = @source
                    """, new { source }));
                Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                    SELECT count(*) FROM events.consumer_receipts
                    WHERE consumer_name = @ConsumerName AND event_id = ANY(@EventIds) AND applied_projection_generation = 0
                    """, new { IdentityProjection.ConsumerName, EventIds = new[] { original.EventId, restriction.EventId } }));
            }
        });

    [PostgreSqlFact]
    public Task WithdrawnPositionLosesItsProofEvenAfterRebuildingThePublishedEdition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var first = await store.AcceptAsync(Edition(1, 'a'), token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(first.BatchId!.Value, "directory", 1), token, 0);
            var person = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.identity WHERE kind = 'person'");
            const string visibleEdge = "SELECT edge_id FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)";

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var profileUrl = $"/api/canonical/entities/{person}";
            var profile = await http.GetFromJsonAsync<JsonElement>(profileUrl);
            Assert.Equal("Camille Exemple", profile.GetProperty("name").GetString());
            var functions = await http.GetFromJsonAsync<JsonElement>($"{profileUrl}/positions");
            var position = Assert.Single(functions.GetProperty("items").EnumerateArray());
            Assert.Equal("Direction", position.GetProperty("title").GetString());
            var proofUrl = $"/api/canonical/sources/{position.GetProperty("sourceReference").GetString()}";
            using var proof = await http.GetAsync(proofUrl);
            Assert.True(proof.Headers.CacheControl?.NoStore);
            var document = await proof.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("edition-1", document.GetProperty("version").GetString());
            Assert.Equal("page 1", document.GetProperty("locator").GetString());

            await store.WithdrawAsync("directory", "observation", "role", token);
            Assert.Empty(await db.QueryAsync<long>(visibleEdge));
            using var withdrawn = await http.GetAsync(proofUrl);
            Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);

            await db.ExecuteAsync("DELETE FROM read_model.projected_identity");
            Assert.True(await projection.RebuildAsync("directory", token));
            var restored = await http.GetFromJsonAsync<JsonElement>(profileUrl);
            Assert.Equal(1, restored.GetProperty("revision").GetInt64());
            var remaining = await http.GetFromJsonAsync<JsonElement>($"{profileUrl}/positions");
            Assert.Empty(remaining.GetProperty("items").EnumerateArray());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            using var rebuilt = await http.GetAsync(proofUrl);
            Assert.Equal(HttpStatusCode.NotFound, rebuilt.StatusCode);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
        });

    [PostgreSqlFact]
    public Task OrganizationPagesSkipWithdrawnPositionsWithoutLosingTheNextVisibleOne() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var edition = Edition(1, 'a');
            var first = edition.Observations.OfType<PositionObservation>().Single();
            var others = Enumerable.Range(2, 5).Select(i => first with
            {
                Evidence = first.Evidence with { ExternalId = $"role-{i}" }
            });
            var result = await store.AcceptAsync(edition with { Observations = [.. edition.Observations, .. others], Received = 6 }, default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);

            var roles = (await db.QueryAsync<(long Id, Guid Organization, string Key)>("""
                SELECT observation_id, organization_id, external_id FROM read_model.position ORDER BY observation_id
                """)).AsList();
            foreach (var role in roles.Take(3))
                await store.WithdrawAsync(edition.Source, "observation", role.Key, default);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/entities/{roles[0].Organization}/positions?limit=2";
            var page = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(roles[4].Id, page.GetProperty("next").GetInt64());
            var last = await http.GetFromJsonAsync<JsonElement>($"{path}&after={roles[4].Id}");
            Assert.Equal(JsonValueKind.Null, last.GetProperty("next").ValueKind);
            var items = page.GetProperty("items").EnumerateArray().Concat(last.GetProperty("items").EnumerateArray());
            Assert.Equal(roles.Skip(3).Select(role => role.Id), items.Select(item => item.GetProperty("evidenceId").GetInt64()));

            var address = $"/api/organizations/{roles[0].Organization}/career?pageSize=2";
            var start = await http.GetFromJsonAsync<JsonElement>(address);
            var end = await http.GetFromJsonAsync<JsonElement>($"{address}&page=2");
            Assert.True(start.GetProperty("hasMore").GetBoolean());
            Assert.False(end.GetProperty("hasMore").GetBoolean());
            var entries = start.GetProperty("items").EnumerateArray().Concat(end.GetProperty("items").EnumerateArray());
            Assert.Equal(roles.Skip(3).Select(role => role.Key).Order(), entries.Select(p => p.GetProperty("id").GetString()).Order());
        });

    [PostgreSqlFact]
    public Task PeopleDirectoryIncludesSomeoneWithoutAPositionAndLinksToTheHoldersPositions() =>
        WithDatabase(async (dataSource, _) =>
        {
            var edition = Edition(1, 'a');
            var person = edition.Observations.OfType<PersonObservation>().Single();
            var unassigned = person with
            {
                Evidence = person.Evidence with { ExternalId = "unassigned" },
                SourceEntityId = "u",
                GivenName = "Alex",
                FamilyName = "Cas"
            };
            var store = new SnapshotStore(dataSource);
            var result = await store.AcceptAsync(edition with { Observations = [.. edition.Observations, unassigned] }, default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var listed = await http.GetFromJsonAsync<JsonElement>("/api/persons");
            Assert.Contains(listed.GetProperty("items").EnumerateArray(), p => p.GetProperty("name").GetString() == "Alex Cas");
            var withoutRole = await http.GetFromJsonAsync<JsonElement>("/api/persons/u");
            Assert.Empty(withoutRole.GetProperty("positions").EnumerateArray());

            const string path = "/api/canonical/directory?kind=person&limit=1";
            var first = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("Alex Cas", Assert.Single(first.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());

            var next = first.GetProperty("next").GetString()!;
            var last = await http.GetFromJsonAsync<JsonElement>($"{path}&after={Uri.EscapeDataString(next)}");
            var numbered = await http.GetFromJsonAsync<JsonElement>($"{path}&page=2");
            Assert.True(JsonElement.DeepEquals(last, numbered));
            var holder = Assert.Single(last.GetProperty("items").EnumerateArray());
            Assert.Equal("Camille Exemple", holder.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("next").ValueKind);

            var id = holder.GetProperty("id").GetGuid();
            var permalink = await http.GetFromJsonAsync<JsonElement>("/api/canonical/entities/resolve?kind=person&sourceId=p");
            Assert.Equal(id, permalink.GetProperty("id").GetGuid());
            var functions = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}/positions");
            Assert.Equal("Direction", Assert.Single(functions.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
        });

    [PostgreSqlFact]
    public Task ChronologySkipsWithdrawnPositionsAndPaginatesDistinctObservationsWithTheSameDates() =>
        WithDatabase(async (dataSource, db) =>
        {
            var edition = Edition(1, 'a');
            var undated = edition.Observations.OfType<PositionObservation>().Single();
            var recent = undated with { Evidence = undated.Evidence with { ExternalId = "recent" }, EffectiveFrom = new DateOnly(2025, 12, 1), EffectiveFromPrecision = "month", EffectiveFromRaw = "12/2025" };
            var tied = recent with { Evidence = recent.Evidence with { ExternalId = "tied-a", ObservedOn = new DateOnly(2025, 12, 31) } };
            var corroborating = tied with { Evidence = tied.Evidence with { ExternalId = "tied-b" } };
            var withdrawn = recent with { Evidence = recent.Evidence with { ExternalId = "withdrawn" }, EffectiveFrom = new DateOnly(2025, 12, 15) };
            var store = new SnapshotStore(dataSource);
            var result = await store.AcceptAsync(edition with
            {
                Observations = [.. edition.Observations, recent, tied, corroborating, withdrawn],
                Received = 5
            }, default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);
            var roles = (await db.QueryAsync<(long Id, Guid Person, Guid Organization, string Key)>("""
                SELECT observation_id, person_id, organization_id, external_id FROM read_model.position ORDER BY observation_id DESC
                """)).AsList();
            var tiedIds = roles.Where(row => row.Key is "tied-a" or "tied-b").Select(row => row.Id).ToArray();
            await store.WithdrawAsync(edition.Source, "observation", withdrawn.Evidence.ExternalId, default);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var id in new[] { roles[0].Person, roles[0].Organization })
            {
                var path = $"/api/canonical/entities/{id}/chronology?limit=2";
                var first = await http.GetFromJsonAsync<JsonElement>(path);
                Assert.Equal([roles.Single(row => row.Key == "recent").Id, tiedIds[0]],
                    first.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("evidenceId").GetInt64()));
                var firstRole = first.GetProperty("items")[0];
                Assert.Equal("2025-12", firstRole.GetProperty("effectiveFrom").GetString());
                Assert.Equal("month", firstRole.GetProperty("effectiveFromPrecision").GetString());
                Assert.Equal("12/2025", firstRole.GetProperty("effectiveFromRaw").GetString());
                var next = first.GetProperty("next").GetString()!;
                Assert.Equal($"2025-12-01/2025-12-31/{tiedIds[0]}", next);
                var last = await http.GetFromJsonAsync<JsonElement>($"{path}&after={Uri.EscapeDataString(next)}");
                var numbered = await http.GetFromJsonAsync<JsonElement>($"{path}&page=2");
                Assert.True(JsonElement.DeepEquals(last, numbered));
                Assert.Equal([tiedIds[1], roles.Single(row => row.Key == "role").Id],
                    last.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("evidenceId").GetInt64()));
                Assert.Equal(JsonValueKind.Null, last.GetProperty("next").ValueKind);
            }
            var career = $"/api/persons/{roles[0].Person}/career?pageSize=2";
            var careerFirst = await http.GetFromJsonAsync<JsonElement>(career);
            var careerLast = await http.GetFromJsonAsync<JsonElement>(career + "&page=2");
            Assert.True(careerFirst.GetProperty("hasMore").GetBoolean());
            Assert.False(careerLast.GetProperty("hasMore").GetBoolean());
            Assert.Equal(4, careerFirst.GetProperty("items").GetArrayLength() + careerLast.GetProperty("items").GetArrayLength());
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(career + "&page=3")).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/persons/{Guid.NewGuid()}/career")).StatusCode);
        });

    [PostgreSqlFact]
    public Task NeighborsSkipWithdrawnEdgesBeforePaginationAndKeepTheirDirection() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var edition = Edition(1, 'a');
            var role = edition.Observations.OfType<PositionObservation>().Single();
            var other = role with { Evidence = role.Evidence with { ExternalId = "second" }, Title = "Conseil" };
            var last = role with { Evidence = role.Evidence with { ExternalId = "third" }, Title = "Mission" };
            var result = await store.AcceptAsync(edition with { Observations = [.. edition.Observations, other, last], Received = 3 }, default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);
            var edges = (await db.QueryAsync<(long Id, Guid Person, Guid Office, string Key, string Title)>("""
                SELECT e.edge_id, e.from_id, e.to_id, o.external_id, e.title
                FROM read_model.graph_edge e JOIN ingestion.observation o ON o.id = e.observation_id
                ORDER BY e.edge_id
                """)).AsList();
            Assert.Equal(3, edges.Count);
            await store.WithdrawAsync(edition.Source, "observation", edges[0].Key, default);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/graph/{edges[0].Office}/neighbors?limit=1&view=summary";
            var query = path + "&direction=incoming&neighborKind=person&relationshipType=HOLDS_OFFICE_AT";
            var page = await http.GetFromJsonAsync<JsonElement>(query);
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(edges[1].Person, item.GetProperty("from").GetProperty("id").GetGuid());
            Assert.Equal(edges[1].Title, item.GetProperty("summary").GetProperty("title").GetString());
            Assert.False(item.TryGetProperty("proof", out _));
            Assert.Equal(edges[1].Id, page.GetProperty("next").GetInt64());
            Assert.True(page.GetProperty("truncated").GetBoolean());

            var next = await http.GetFromJsonAsync<JsonElement>($"{query}&after={edges[1].Id}");
            Assert.Equal(edges[2].Id, Assert.Single(next.GetProperty("items").EnumerateArray()).GetProperty("edgeId").GetInt64());
            Assert.Equal(JsonValueKind.Null, next.GetProperty("next").ValueKind);
            Assert.False(next.GetProperty("truncated").GetBoolean());
            var reverse = await http.GetFromJsonAsync<JsonElement>(path + "&direction=outgoing");
            Assert.Empty(reverse.GetProperty("items").EnumerateArray());
            var otherKind = await http.GetFromJsonAsync<JsonElement>(path + "&neighborKind=organization");
            Assert.Empty(otherKind.GetProperty("items").EnumerateArray());
            var otherRelation = await http.GetFromJsonAsync<JsonElement>(path + "&relationshipType=MANAGES");
            Assert.Empty(otherRelation.GetProperty("items").EnumerateArray());
        });

    [PostgreSqlFact]
    public Task ExpansionFollowsTwoPositionsOnceAndStopsAtTheFirstMissingSupport() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var (id, _, source) = await ProjectColleaguesAsync(store, dataSource, db);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/graph/{id}/expand?maxDepth=3&view=summary";
            var full = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(3, full.GetProperty("nodes").GetArrayLength());
            Assert.Equal(["Direction", "Conseil"], full.GetProperty("edges").EnumerateArray()
                .Select(edge => edge.GetProperty("summary").GetProperty("title").GetString()));
            Assert.False(full.GetProperty("truncated").GetBoolean());

            var limited = await http.GetFromJsonAsync<JsonElement>(path + "&maxNodes=2");
            Assert.Single(limited.GetProperty("edges").EnumerateArray());
            Assert.True(limited.GetProperty("truncated").GetBoolean());

            await store.WithdrawAsync(source, "observation", "second", default);
            var remaining = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(2, remaining.GetProperty("nodes").GetArrayLength());
            Assert.Single(remaining.GetProperty("edges").EnumerateArray());
            Assert.False(remaining.GetProperty("truncated").GetBoolean());
        });

    [PostgreSqlFact]
    public Task PathBetweenColleaguesDistinguishesSearchLimitFromLossOfTheSupportingPosition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var (first, second, source) = await ProjectColleaguesAsync(store, dataSource, db);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/graph/path?fromId={first}&toId={second}";
            var limited = await http.GetFromJsonAsync<JsonElement>(path + "&maxDepth=1");
            Assert.False(limited.GetProperty("found").GetBoolean());
            Assert.True(limited.GetProperty("truncated").GetBoolean());
            Assert.Empty(limited.GetProperty("edges").EnumerateArray());

            var full = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.True(full.GetProperty("found").GetBoolean());
            Assert.False(full.GetProperty("truncated").GetBoolean());
            Assert.Equal(3, full.GetProperty("nodes").GetArrayLength());
            Assert.Equal([first, second], full.GetProperty("edges").EnumerateArray()
                .Select(edge => edge.GetProperty("from").GetProperty("id").GetGuid()));

            await store.WithdrawAsync(source, "observation", "second", default);
            var missing = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.False(missing.GetProperty("found").GetBoolean());
            Assert.False(missing.GetProperty("truncated").GetBoolean());
            Assert.Empty(missing.GetProperty("nodes").EnumerateArray());
            Assert.Empty(missing.GetProperty("edges").EnumerateArray());
        });

    [PostgreSqlFact]
    public Task CommonOfficeNeedsBothColleaguesToHaveAVisiblePosition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var (first, second, source) = await ProjectColleaguesAsync(store, dataSource, db);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/graph/common?leftId={first}&rightId={second}&maxEdges=2";
            var page = await http.GetFromJsonAsync<JsonElement>(path + "&direction=outgoing");
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.False(page.GetProperty("truncated").GetBoolean());
            Assert.Equal("Service", item.GetProperty("node").GetProperty("name").GetString());
            Assert.Equal(first, Assert.Single(item.GetProperty("leftEdges").EnumerateArray()).GetProperty("from").GetProperty("id").GetGuid());
            Assert.Equal(second, Assert.Single(item.GetProperty("rightEdges").EnumerateArray()).GetProperty("from").GetProperty("id").GetGuid());

            var reverse = await http.GetFromJsonAsync<JsonElement>(path + "&direction=incoming");
            Assert.Empty(reverse.GetProperty("items").EnumerateArray());
            await store.WithdrawAsync(source, "observation", "second", default);
            var remaining = await http.GetFromJsonAsync<JsonElement>(path);
            Assert.Empty(remaining.GetProperty("items").EnumerateArray());
            Assert.False(remaining.GetProperty("truncated").GetBoolean());
        });

    [PostgreSqlFact]
    public Task EdgeProofAndItsExactSourceLinkDisappearWithThePosition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var (first, second, source) = await ProjectColleaguesAsync(store, dataSource, db);
            var edge = await db.QuerySingleAsync<long>("SELECT edge_id FROM read_model.graph_edge WHERE from_id = @first", new { first });
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/canonical/graph/edges/{edge}/evidence";
            var page = await http.GetFromJsonAsync<JsonElement>($"{path}?rootId={first}");
            var proof = page.GetProperty("proof");
            Assert.Equal("role", proof.GetProperty("observationKey").GetString());
            Assert.Equal("page 1", proof.GetProperty("locator").GetString());
            Assert.Equal(new string('a', 64), proof.GetProperty("documentSha256").GetString());
            Assert.Empty(page.GetProperty("corroboratingProofs").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{path}?rootId={second}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path + "?after=notice:-1")).StatusCode);

            var link = $"/api/canonical/sources/pg1:edge-{edge}:{source}:1:cm9sZQ";
            var piece = await http.GetFromJsonAsync<JsonElement>(link);
            Assert.Equal(proof.GetProperty("documentVersion").GetString(), piece.GetProperty("version").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(link.Replace("cm9sZQ", "c2Vjb25k"))).StatusCode);

            await store.WithdrawAsync(source, "observation", "role", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(link)).StatusCode);
        });

    [PostgreSqlFact]
    public Task HistoricalDocumentAndEntityPermalinksFollowTheSameWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var first = await store.AcceptAsync(Edition(1, 'a') with { Source = "dila" }, default);
            var projection = new IdentityProjection(dataSource);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(first.BatchId!.Value, "dila", 1), default);
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string catalogue = "/api/sources?page=1&pageSize=1";
            var id = "dila:" + new string('a', 64) + ":v2";
            var person = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.identity WHERE kind = 'person'");
            var document = "/api/sources/" + id;
            const string entity = "/api/canonical/sources/pg1:entity:dila:1:cGVyc29u";
            var listed = Assert.Single((await client.GetFromJsonAsync<JsonElement>(catalogue)).GetProperty("items").EnumerateArray());
            Assert.Equal(id, listed.GetProperty("id").GetString());
            Assert.Equal("directory", (await client.GetFromJsonAsync<JsonElement>(document)).GetProperty("externalId").GetString());
            Assert.Equal("person", (await client.GetFromJsonAsync<JsonElement>(entity)).GetProperty("observationKey").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entity.Replace("entity", "decision"))).StatusCode);

            await store.WithdrawAsync("dila", "document", id, default);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>(catalogue)).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(document)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entity)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/canonical/entities/{person}")).StatusCode);
            Assert.Empty(await db.QueryAsync<long>("SELECT edge_id FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)"));
        });

    [PostgreSqlFact]
    public Task ADirectoryGroupingIsNotSubordinationAndItsProofRequiresBothEndpoints() =>
        WithDatabase(async (dataSource, db) =>
        {
            var edition = Edition(1, 'a');
            var office = (OrganizationObservation)edition.Observations[1];
            var section = office with
            {
                Evidence = office.Evidence with { ExternalId = "section" },
                SourceEntityId = "section",
                DisplayName = "Collectivités",
                OrganizationKind = "directory_group"
            };
            var link = new RelationshipObservation(office.Evidence with { ExternalId = "link" }, "o", "section", "DIRECTORY_GROUPING");
            var store = new SnapshotStore(dataSource);
            var result = await store.AcceptAsync(edition with
            {
                Source = "dila",
                Observations = [office, section, link],
                Received = 3,
                MinimumCoverage = new Dictionary<string, int> { ["relationship"] = 1 }
            }, default);
            var projection = new IdentityProjection(dataSource);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "dila", result.Revision), default);
            await AssertReplayAsync(db, projection, "dila");
            var id = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.identity WHERE source_entity_id = 'o'");
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string roots = "/api/canonical/directory?kind=organization&view=roots";
            var root = (await client.GetFromJsonAsync<JsonElement>(roots)).GetProperty("items").EnumerateArray().Single();
            Assert.Equal("Collectivités", root.GetProperty("name").GetString());
            var path = $"/api/canonical/entities/{id}/relationships";
            var row = (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray().Single();
            Assert.Equal("DIRECTORY_GROUPING", row.GetProperty("relationshipType").GetString());
            Assert.Equal(root.GetProperty("id").GetGuid(), row.GetProperty("objectId").GetGuid());
            var proof = "/api/canonical/sources/" + row.GetProperty("sourceReference").GetString();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(proof)).StatusCode);

            const string directory = "/api/organizations";
            var legacy = await client.GetFromJsonAsync<JsonElement>(directory + "?roots=true&source=dila");
            Assert.Equal(root.GetProperty("id").GetGuid(), legacy.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid());
            var profile = await client.GetFromJsonAsync<JsonElement>(directory + "/o");
            var parent = profile.GetProperty("parents").EnumerateArray().Single();
            Assert.True(parent.GetProperty("directoryGrouping").GetBoolean());
            Assert.Equal(row.GetProperty("sourceReference").GetString(), parent.GetProperty("sources")[0].GetProperty("id").GetString());

            await store.WithdrawAsync("dila", "observation", "section", default);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(directory + "/section")).StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>($"{directory}/{id}")).GetProperty("parents").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(proof)).StatusCode);
            Assert.True(await projection.RebuildAsync("dila", default));
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray());
            Assert.Empty(await db.QueryAsync<long>("SELECT edge_id FROM read_model.graph_relation"));
        });

    [PostgreSqlFact]
    public Task OrganizationSearchLosesFormerNameAndAcronymProofWhenTheEditionIsWithdrawn() =>
        WithDatabase(async (dataSource, _) =>
        {
            const string source = "dila";
            const string name = "Office des constellations";
            const string formerName = "Bureau des éphémérides";
            const string acronym = "OCX";
            var edition = Edition(1, 'a');
            var organization = edition.Observations.OfType<OrganizationObservation>().Single() with
            {
                SourceEntityId = "office-constellations",
                DisplayName = name,
                FormerNames = [formerName],
                Acronym = acronym
            };
            var store = new SnapshotStore(dataSource);
            var accepted = await store.AcceptAsync(edition with
            {
                Source = source,
                Observations = [organization],
                MinimumCoverage = new Dictionary<string, int> { ["organization"] = 1 }
            }, default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var resolution = $"/api/canonical/search/organization?identity={organization.SourceEntityId}";
            var resolved = await http.GetFromJsonAsync<JsonElement>(resolution);
            Assert.Equal("organization", resolved.GetProperty("kind").GetString());
            Assert.Equal(name, resolved.GetProperty("name").GetString());
            var id = resolved.GetProperty("id").GetGuid();

            var searches = new[] { formerName, acronym }
                .Select(query => $"/api/canonical/search?q={Uri.EscapeDataString(query)}&kind=organization")
                .ToArray();
            foreach (var search in searches)
            {
                var match = Assert.Single((await http.GetFromJsonAsync<JsonElement>($"{search}&source={source}"))
                    .GetProperty("items").EnumerateArray());
                Assert.Equal(id, match.GetProperty("id").GetGuid());
                Assert.Equal(name, match.GetProperty("name").GetString());
                var fact = Assert.Single(match.GetProperty("matchedFacts").EnumerateArray());
                Assert.Equal(source, fact.GetProperty("source").GetString());
                Assert.Equal(accepted.Revision, fact.GetProperty("revision").GetInt64());
                Assert.Equal(organization.Evidence.ExternalId, fact.GetProperty("observationKey").GetString());
            }

            var otherSource = await http.GetFromJsonAsync<JsonElement>($"{searches[0]}&source=hatvp");
            Assert.Empty(otherSource.GetProperty("items").EnumerateArray());

            await store.WithdrawAsync(source, "document", edition.Document.ExternalId, default);
            foreach (var search in searches)
            {
                var withdrawn = await http.GetFromJsonAsync<JsonElement>($"{search}&source={source}");
                Assert.Empty(withdrawn.GetProperty("items").EnumerateArray());
            }

            using var withdrawnOrganization = await http.GetAsync(resolution);
            Assert.Equal(HttpStatusCode.NotFound, withdrawnOrganization.StatusCode);
        });

    [PostgreSqlFact]
    public Task AssembleeEditionPublishesMandatesAndDeclaredProfessionWithIndependentlyWithdrawableProof() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string actorId = "PA999999";
            const string profession = "Relieuse d’art";
            const string actorLocator = "json/acteur/PA999999.json#$.acteur";
            const string professionLocator = actorLocator + ".profession.libelleCourant";
            const string filename = "AMO20_dep_sen_min_tous_mandats_et_organes.json.zip";
            const string editionDate = "2026-03-02";
            var digest = new string('a', 64);
            var document = new SourceDocument($"assemblee:{digest}", "Assemblée nationale", "Mandats et organes", filename,
                AssembleeConnector.ExportUrl, "Mandats et organes", "2026-03-03T08:00:00Z", null, filename,
                "Licence ouverte Etalab", digest);
            var actor = new AssembleeActor(actorId, "Camille", "Exemple", actorLocator + ".etatCivil.ident", profession,
                professionLocator);
            var assembly = new AssembleeBody("PO999991", "Assemblée nationale", "ASSEMBLEE", "json/organe/PO999991.json#$.organe");
            var group = new AssembleeBody("PO999992", "Groupe des constellations", "GP", "json/organe/PO999992.json#$.organe");
            var seat = new AssembleeMandate("PM999991", actorId, assembly.ExternalId, assembly.Type, "Députée",
                new DateOnly(2024, 7, 8), new DateOnly(2025, 10, 4), new DateOnly(2024, 7, 10),
                actorLocator + ".mandats.mandat[0]");
            var membership = new AssembleeMandate("PM999992", actorId, group.ExternalId, group.Type, "Membre",
                new DateOnly(2024, 7, 15), new DateOnly(2025, 10, 3), new DateOnly(2024, 7, 16),
                actorLocator + ".mandats.mandat[1]");
            var mention = new ParliamentaryCollaboration(actorId, seat.ExternalId, assembly.ExternalId, "Ari", "Exemple",
                null, null, seat.Locator + ".collaborateurs.collaborateur");
            var snapshot = new AssembleeSnapshot(document, [actor], [assembly, group], [seat, membership], [mention],
                Received: 2, Excluded: 0, Rejected: 0, VersionUpdatedAt: editionDate + "T08:00:00Z");
            var edition = AssembleeObservations.Map(snapshot) with
            {
                MinimumCoverage = new Dictionary<string, int>
                {
                    ["parliamentary_actor"] = 1,
                    ["organization"] = 2,
                    ["parliamentary_mandate"] = 2,
                    ["parliamentary_collaboration"] = 1
                }
            };

            var store = new SnapshotStore(dataSource);
            var result = await store.AcceptAsync(edition, default);
            Assert.Equal("accepted", result.Outcome);
            var projection = new IdentityProjection(dataSource);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);
            await AssertReplayAsync(db, projection, edition.Source);
            var person = await db.QuerySingleAsync<Guid>(
                "SELECT entity_id FROM read_model.identity WHERE source_entity_id = @key", new { key = $"assemblee:person:{actorId}" });
            var employer = await db.QuerySingleAsync<Guid>("SELECT employer_person_id FROM ingestion.public_parliamentary_collaboration");
            Assert.Equal(person, employer);
            Assert.Equal("provisional", await db.QuerySingleAsync<string>(
                "SELECT read_model.directory_identity_state(person_id) FROM ingestion.public_parliamentary_collaboration"));

            var correction = edition.Document with { Sha256 = new string('b', 64), ProviderUpdatedAt = edition.Document.ProviderUpdatedAt!.Value.AddHours(1) };
            await store.WithdrawAsync(edition.Source, "document", $"assemblee:{correction.Sha256}:mandates-v5", default);
            Assert.Equal("withdrawn", (await store.AcceptAsync(edition with { Document = correction }, default)).Outcome);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var profileUrl = $"/api/canonical/entities/{person}";
            async Task<JsonElement[]> PositionsAsync() =>
                (await http.GetFromJsonAsync<JsonElement>($"{profileUrl}/positions")).GetProperty("items").EnumerateArray().ToArray();
            static string ProofUrl(JsonElement item) => $"/api/canonical/sources/{item.GetProperty("sourceReference").GetString()}";

            var positions = await PositionsAsync();
            Assert.Equal(3, positions.Length);
            foreach (var (mandate, body) in new[] { (seat, assembly), (membership, group) })
            {
                var position = Assert.Single(positions, item => item.GetProperty("title").GetString() == mandate.Title);
                Assert.Equal(body.Name, position.GetProperty("organizationName").GetString());
                Assert.Equal(mandate.StartsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    position.GetProperty("effectiveFrom").GetString());
                Assert.Equal(mandate.EndsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    position.GetProperty("effectiveTo").GetString());
                var publishedOn = mandate.PublishedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                Assert.Equal(publishedOn, position.GetProperty("publishedOn").GetString());
                var proof = await http.GetFromJsonAsync<JsonElement>(ProofUrl(position));
                Assert.Equal(mandate.Locator, proof.GetProperty("locator").GetString());
                Assert.Equal(publishedOn, proof.GetProperty("publishedAt").GetString());
            }

            var declared = Assert.Single(positions, item => item.GetProperty("positionKind").GetString() == "declared_profession");
            Assert.Equal(profession, declared.GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.Null, declared.GetProperty("organizationId").ValueKind);
            Assert.Equal(JsonValueKind.Null, declared.GetProperty("effectiveFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, declared.GetProperty("effectiveTo").ValueKind);
            var profile = await http.GetFromJsonAsync<JsonElement>(profileUrl);
            var mandateEntry = Assert.Single(profile.GetProperty("parliamentaryMandates").EnumerateArray());
            Assert.Equal($"assemblee:person:{actorId}", mandateEntry.GetProperty("sourceId").GetString());
            var professionEntry = Assert.Single(profile.GetProperty("declaredProfessions").EnumerateArray());
            Assert.Equal(profession, professionEntry.GetProperty("label").GetString());
            Assert.Equal(ProofUrl(declared), ProofUrl(professionEntry));
            var historical = await http.GetFromJsonAsync<JsonElement>($"/api/persons/assemblee:person:{actorId}");
            var occupation = Assert.Single(historical.GetProperty("declaredProfessions").EnumerateArray());
            Assert.Equal(ProofUrl(declared), ProofUrl(occupation.GetProperty("evidence")));
            Assert.DoesNotContain(historical.GetProperty("positions").EnumerateArray(), p => p.GetProperty("title").GetString() == profession);
            var professionProof = await http.GetFromJsonAsync<JsonElement>(ProofUrl(professionEntry));
            Assert.Equal(professionLocator, professionProof.GetProperty("locator").GetString());
            Assert.Equal(document.Url, professionProof.GetProperty("url").GetString());
            Assert.Equal(editionDate, professionProof.GetProperty("publishedAt").GetString());

            var seatPosition = Assert.Single(positions, item => item.GetProperty("title").GetString() == seat.Title);
            async Task<JsonElement[]> MentionsAsync(string path) =>
                (await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray().ToArray();

            var details = $"{profileUrl}/collaborations";
            const string search = "/api/canonical/collaborations?q=exemple%20ari";
            const string export = "/api/canonical/collaborations/export?q=camille";
            var collaboration = Assert.Single(await MentionsAsync(details));
            Assert.Equal(person, collaboration.GetProperty("employerPersonId").GetGuid());
            Assert.Equal(seatPosition.GetProperty("evidenceId").GetInt64(), collaboration.GetProperty("employerPositionEvidenceId").GetInt64());
            Assert.Equal(mention.Locator, (await http.GetFromJsonAsync<JsonElement>(ProofUrl(collaboration))).GetProperty("locator").GetString());
            var hit = Assert.Single(await MentionsAsync(search));
            Assert.Equal(ProofUrl(collaboration), ProofUrl(hit));
            Assert.Equal(JsonValueKind.Null, hit.GetProperty("startDate").ValueKind);
            Assert.Equal(ProofUrl(hit), ProofUrl(Assert.Single(await MentionsAsync(export))));

            await store.WithdrawAsync(edition.Source, "observation", seat.ExternalId, default);
            Assert.Empty(await MentionsAsync(details));
            Assert.Empty(await MentionsAsync(search));
            Assert.Empty(await MentionsAsync(export));
            using var withdrawnCollaboration = await http.GetAsync(ProofUrl(collaboration));
            Assert.Equal(HttpStatusCode.NotFound, withdrawnCollaboration.StatusCode);
            using var withdrawnMandate = await http.GetAsync(ProofUrl(seatPosition));
            Assert.Equal(HttpStatusCode.NotFound, withdrawnMandate.StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(profileUrl)).GetProperty("parliamentaryMandates").EnumerateArray());
            var afterSeat = await PositionsAsync();
            Assert.Equal(2, afterSeat.Length);
            Assert.Contains(afterSeat, item => item.GetProperty("title").GetString() == membership.Title);
            Assert.Contains(afterSeat, item => ProofUrl(item) == ProofUrl(declared));

            await store.WithdrawAsync(edition.Source, "observation", declared.GetProperty("observationKey").GetString()!, default);
            using var withdrawnProfession = await http.GetAsync(ProofUrl(declared));
            Assert.Equal(HttpStatusCode.NotFound, withdrawnProfession.StatusCode);
            var updatedProfile = await http.GetFromJsonAsync<JsonElement>(profileUrl);
            Assert.Empty(updatedProfile.GetProperty("declaredProfessions").EnumerateArray());
            var remaining = Assert.Single(await PositionsAsync());
            Assert.Equal(membership.Title, remaining.GetProperty("title").GetString());
            using var remainingProof = await http.GetAsync(ProofUrl(remaining));
            Assert.Equal(HttpStatusCode.OK, remainingProof.StatusCode);
        });

    [PostgreSqlFact]
    public Task HatvpDeclarantWithdrawalSurvivesANameCorrectionAndPreservesTheOtherVersion() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = HatvpConnector.Source;
            const string uuid = "00000000-0000-4000-8000-000000000001";
            const string filename = "declarations.xml";
            var collected = new DateTimeOffset(2026, 3, 3, 8, 0, 0, TimeSpan.Zero);
            var digest = new string('a', 64);
            var document = new SourceDocument($"{source}:{digest}", "HATVP", "Déclarations publiques", filename,
                HatvpConnector.ExportUrl, "Déclarations publiques", collected.ToString("O"), null,
                filename, "Licence ouverte Etalab", digest);

            HatvpDeclaration Declaration(string version, string familyName, HatvpDate filedAt)
            {
                var locator = $"/declarations/declaration[{version}]";
                HatvpField Field(string value, string name) => new(value, $"{locator}/{name}");
                return new HatvpDeclaration(Field(uuid, "uuid"), Field(version, "declarationVersion"),
                    Field("DI", "general/typeDeclaration/id"), null, filedAt,
                    Field("Camille", "general/declarant/prenom"), Field(familyName, "general/declarant/nom"),
                    null, null, null, null, null, null, null, null, null, locator, []);
            }

            var original = Declaration("1", "Témoin-Exemple", new HatvpDate("Non renseignée", null, null, null, null));
            var otherVersion = Declaration("2", "Ancien-Exemple", new HatvpDate("03/2026", "2026-03", "month",
                new DateTime(2026, 3, 1), new DateOnly(2026, 3, 31).ToDateTime(TimeOnly.MaxValue)));
            var snapshot = new HatvpSnapshot(document, collected, [original, otherVersion], 2, 0, 0, 0);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            async Task<(ObservationSnapshot Edition, long Revision)> PublishAsync(HatvpSnapshot export)
            {
                var edition = HatvpObservations.BuildSnapshot(export, default) with
                {
                    MinimumCoverage = new Dictionary<string, int> { ["declaration"] = 1 }
                };
                var accepted = await store.AcceptAsync(edition, default);
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
                return (edition, accepted.Revision);
            }

            Task<IEnumerable<(string Version, string? FiledOn, string? Precision, long Revision)>> ReadDeclarationsAsync() =>
                db.QueryAsync<(string, string?, string?, long)>("""
                    SELECT provider_version, filed_value, filed_precision, revision FROM read_model.declaration
                    WHERE source = @source AND provider_id::text = @uuid ORDER BY provider_version
                    """, new { source, uuid });

            var first = await PublishAsync(snapshot);
            Assert.Collection(await ReadDeclarationsAsync(),
                row => Assert.Equal<(string, string?, string?, long)>(("1", null, null, first.Revision), row),
                row => Assert.Equal<(string, string?, string?, long)>(("2", "2026-03", "month", first.Revision), row));
            var declarant = Assert.Single(first.Edition.Observations.OfType<PersonObservation>(),
                person => person.FamilyName == original.FamilyName.Value);
            await store.WithdrawAsync(source, "observation", declarant.Evidence.ExternalId, default);
            Assert.Equal("2", Assert.Single(await ReadDeclarationsAsync()).Version);

            var nextDigest = new string('b', 64);
            var corrected = original with { FamilyName = original.FamilyName with { Value = "Corrigé-Exemple" } };
            var next = await PublishAsync(snapshot with
            {
                Document = document with { Id = $"{source}:{nextDigest}", Sha256 = nextDigest, CollectedAt = collected.AddDays(1).ToString("O") },
                ExportLastModified = collected.AddDays(1),
                Declarations = [corrected, otherVersion]
            });
            Assert.Equal<(string, string?, string?, long)>(("2", "2026-03", "month", next.Revision),
                Assert.Single(await ReadDeclarationsAsync()));
        });

    [PostgreSqlFact]
    public Task HatvpMunicipalCheckIgnoresAResponseStartedBeforeTheCorrection() =>
        WithDatabase(async (_, db) =>
        {
            const string code = "99999";
            var start = DateTimeOffset.UtcNow;
            Task<bool> RecordAsync(int minute, string? siren) => db.QuerySingleAsync<bool>("""
                SELECT ingestion.record_hatvp_municipal_current(@code, @siren, @name, @started, @finished)
                """, new { code, siren, name = siren is null ? null : "COMMUNE", started = start.AddMinutes(minute), finished = start.AddMinutes(minute + 1) });

            Assert.True(await RecordAsync(0, "123456782"));
            Assert.True(await RecordAsync(3, null));
            Assert.False(await RecordAsync(2, "123456782"));
            Assert.Null(await db.QuerySingleAsync<string?>(
                "SELECT siren FROM ingestion.hatvp_municipal_code_check WHERE municipality_code = @code", new { code }));
            Assert.True(await RecordAsync(5, "123456782"));
        });

    [PostgreSqlFact]
    public Task HatvpParliamentLinkRecoversWhenTheCompetingChamberReferenceIsWithdrawn() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = "hatvp-parliament-proofs";
            const string uuid = "00000000-0000-4000-8000-000000000017";
            const string version = "1";
            const string actorId = "PA999991";
            const string actorKey = "assemblee:person:" + actorId;
            const string actorPath = "json/acteur/" + actorId + ".json#$.acteur";
            const string filingLocator = "/declarations/declaration[1]";
            var collected = new DateTimeOffset(2026, 3, 3, 8, 0, 0, TimeSpan.Zero);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            async Task<Guid> PublishAsync(ObservationSnapshot edition)
            {
                var accepted = await store.AcceptAsync(edition, default);
                Assert.Equal("accepted", accepted.Outcome);
                var batch = ObservationBatchAccepted.Create(accepted.BatchId!.Value, edition.Source, accepted.Revision);
                await projection.ProjectAsync(batch, default);
                return batch.ImportId;
            }

            var assemblyDocument = new SourceDocument("assemblee-test", "Assemblée nationale", "Mandats et organes", "assemblee-test",
                AssembleeConnector.ExportUrl, "Mandats et organes", collected.ToString("O"), null, "amo.json.zip", "Licence ouverte Etalab", new string('a', 64));
            var actor = new AssembleeActor(actorId, "Alba", "Rivage-Exemple", actorPath + ".etatCivil.ident", null, null);
            var chamber = new AssembleeBody("PO999991", "Assemblée nationale", "ASSEMBLEE", "json/organe/PO999991.json#$.organe");
            var mandate = new AssembleeMandate("PM999991", actorId, chamber.ExternalId, chamber.Type, "Députée",
                new DateOnly(2024, 7, 8), null, null, actorPath + ".mandats.mandat[0]");
            await PublishAsync(AssembleeObservations.Map(new AssembleeSnapshot(assemblyDocument, [actor], [chamber], [mandate], [],
                Received: 1, Excluded: 0, Rejected: 0, VersionUpdatedAt: collected.ToString("O"))) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["parliamentary_actor"] = 1, ["parliamentary_mandate"] = 1 }
            });

            var export = new SourceDocument("hatvp-test", "HATVP", "Déclarations publiques", "hatvp-test", HatvpConnector.ExportUrl,
                "Déclarations publiques", collected.ToString("O"), null, "declarations.xml", "Licence ouverte Etalab", new string('b', 64));
            HatvpField Field(string value, string name) => new(value, $"{filingLocator}/{name}");
            var filingDate = collected.Date.AddDays(-1);
            var filing = new HatvpDeclaration(Field(uuid, "uuid"), Field(version, "declarationVersion"), Field("DI", "general/typeDeclaration/id"),
                null, new HatvpDate("02/03/2026", "2026-03-02", "day", filingDate, filingDate.AddDays(1).AddTicks(-1)),
                Field(actor.GivenName, "general/declarant/prenom"), Field(actor.FamilyName, "general/declarant/nom"),
                null, null, null, null, null, null, null, null, null, filingLocator, []);
            var hatvp = HatvpObservations.BuildSnapshot(new HatvpSnapshot(export, collected, [filing], 1, 0, 0, 0), default) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["declaration"] = 1 }
            };
            var exportBatch = await PublishAsync(hatvp);

            Task<long> ArchiveAsync(string key, string url, string digest) => db.QuerySingleAsync<long>("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                VALUES (@source, @key, '1', 'HATVP', 'Preuve parlementaire', @url, 'Licence ouverte Etalab', now(), @digest) RETURNING id
                """, new { source, key, url, digest });
            var indexId = await ArchiveAsync("hatvp:parliament-references:liste.csv:" + new string('c', 64),
                HatvpParliamentReferences.ListUrl, new string('c', 64));
            await db.ExecuteAsync("INSERT INTO ingestion.hatvp_parliament_index (source, document_id, observed_at) VALUES (@source, @indexId, now())",
                new { source, indexId });

            Task IndexAsync(HatvpParliamentReference reference) =>
                db.ExecuteAsync("""
                    INSERT INTO ingestion.hatvp_parliament_reference (id, actor_key, dossier_url, xml_filename, last_index_id, active_since)
                    VALUES (@Id, @ActorId, @DossierUrl, @XmlFilename, @indexId, now());
                    INSERT INTO ingestion.hatvp_parliament_index_entry (index_id, reference_id, locator) VALUES (@indexId, @Id, @Locator);
                    """, new { reference.Id, reference.ActorId, reference.DossierUrl, reference.XmlFilename, reference.Locator, indexId });

            async Task AddReferenceAsync(HatvpParliamentReference reference, string digest)
            {
                await IndexAsync(reference);
                var xmlId = await ArchiveAsync("hatvp:parliament-xml:" + digest,
                    "https://www.hatvp.fr/livraison/dossiers/" + reference.XmlFilename, digest);
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.hatvp_parliament_xml_proof (reference_id, document_id, declaration_id, declaration_version)
                    VALUES (@Id, @xmlId, @uuid, @version);
                    UPDATE ingestion.hatvp_parliament_reference
                    SET check_revision = 1, outcome = 'checked', checked_at = now(), xml_document_id = @xmlId, proved_at = now(),
                        valid_until = now() + interval '45 days', checked_export_batch_id = @exportBatch, checked_export_matched = true
                    WHERE id = @Id;
                    """, new
                {
                    reference.Id,
                    xmlId,
                    uuid,
                    version,
                    exportBatch
                });
                Assert.True(await projection.RebuildAsync(source, default));
            }

            Task<Guid> PersonIdAsync(string key) => db.QuerySingleAsync<Guid>(
                "SELECT entity_id FROM read_model.identity WHERE source_entity_id = @key", new { key });
            var canonical = await PersonIdAsync(actorKey);
            var alias = await PersonIdAsync(Assert.Single(hatvp.Observations.OfType<PersonObservation>()).SourceEntityId);
            Task<IEnumerable<Guid>> PublicLinksAsync() => db.QueryAsync<Guid>(
                "SELECT canonical_id FROM read_model.current_person_link WHERE alias_id = @alias", new { alias });
            Task<IEnumerable<(string Reference, string Uuid, string Version)>> PublicProofsAsync() =>
                db.QueryAsync<(string, string, string)>("""
                    SELECT reference_id, declaration_id, declaration_version FROM read_model.hatvp_parliament_identity_link_evidence
                    WHERE (canonical_id, alias_id) = (@canonical, @alias)
                    """, new { canonical, alias });

            var first = new HatvpParliamentReference(actorKey, "https://www.hatvp.fr/pages_nominatives/rivage-exemple", "deputee-exemple.xml", "csv:row:2");
            var competing = new HatvpParliamentReference("senat:person:99999F", "https://www.hatvp.fr/pages_nominatives/verger-exemple", "senateur-exemple.xml", "csv:row:3");
            var firstDigest = new string('d', 64);
            await AddReferenceAsync(first, firstDigest);
            Assert.Equal(canonical, Assert.Single(await PublicLinksAsync()));
            await db.ExecuteAsync("""
                UPDATE knowledge.identity_candidate SET state = 'superseded' WHERE method = 'exact_hatvp_parliament_declaration'
                """);
            Assert.Empty(await PublicLinksAsync());
            var recovery = new IdentityOperations(dataSource);
            Assert.False(await recovery.ReviewNextAsync(new FilingIdentityReview(), default));
            Assert.Equal(canonical, Assert.Single(await PublicLinksAsync()));
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM knowledge.identity_reconciliation_run)"));
            Assert.Equal((first.Id, uuid, version), Assert.Single(await PublicProofsAsync()));

            var sameDossier = new HatvpParliamentReference(competing.ActorId, first.DossierUrl, "autre-exemple.xml", "csv:row:4");
            foreach (var (conflict, digest) in new[] { (competing, 'e'), (sameDossier, 'f') })
            {
                await AddReferenceAsync(conflict, new string(digest, 64));
                Assert.Empty(await PublicLinksAsync());
                Assert.Empty(await PublicProofsAsync());
                Assert.Equal(alias, await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.disputed_filing"));

                if (conflict == competing)
                {
                    // A third actor claims the second dossier in the index, without fetching another XML.
                    await IndexAsync(new("assemblee:person:PA999992", competing.DossierUrl, "tiers.xml", "csv:row:5"));
                    Assert.True(await projection.RebuildAsync(source, default));
                    Assert.Empty(await PublicLinksAsync());
                    Assert.Empty(await PublicProofsAsync());
                    Assert.Equal(alias, await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.disputed_filing"));
                    Assert.Null(await db.QuerySingleAsync<string?>("SELECT read_model.declaration_url(@uuid, @version)", new { uuid, version }));
                }

                await store.WithdrawAsync(source, "observation", conflict.Id, default);
                Assert.Equal(canonical, Assert.Single(await PublicLinksAsync()));
                Assert.Equal((first.Id, uuid, version), Assert.Single(await PublicProofsAsync()));
                Assert.False(await db.QuerySingleAsync<bool>("SELECT EXISTS (SELECT FROM read_model.disputed_filing)"));
            }

            // The archive and declaration have different independent proofs for
            // the same anchor. A denial between them must reach both paths.
            await PublishAsync(AssembleeObservations.Map(new AssembleeSnapshot(
                assemblyDocument with { Url = AssembleeConnector.ArchiveUrl, Sha256 = new string('9', 64) },
                [actor], [chamber], [mandate], [], Received: 1, Excluded: 0, Rejected: 0,
                VersionUpdatedAt: collected.ToString("O")), AssembleeConnector.ArchiveSource) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["person"] = 1, ["position"] = 1 }
            });
            var archiveId = await db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = 'assemblee-archives'
                    AND source_entity_id = @actorKey
                """, new { actorKey });
            Task<Guid> ArchiveAnchor() => db.QuerySingleAsync<Guid>(
                "SELECT read_model.directory_visible_anchor(@archiveId)", new { archiveId });
            Assert.Equal(canonical, await ArchiveAnchor());
            var operations = new IdentityExclusions(dataSource);
            var declarantKey = Assert.Single(hatvp.Observations.OfType<PersonObservation>()).SourceEntityId;
            var exclusion = JsonSerializer.Serialize(new[]
            {
                new
                {
                    left = new { source = "assemblee-archives", sourceEntityId = actorKey },
                    right = new { source = "hatvp", sourceEntityId = declarantKey },
                    reason = "Les deux fiches ne désignent pas la même personne"
                }
            });
            Assert.Equal(1, await operations.ApplyAsync(false, new StringReader(exclusion), default));
            Assert.Equal(archiveId, await ArchiveAnchor());
            Assert.Empty(await PublicLinksAsync());
            Assert.Equal((first.Id, uuid, version), Assert.Single(await PublicProofsAsync()));
            Assert.Equal(1, await operations.ApplyAsync(true, new StringReader(exclusion), default));
            Assert.Equal(canonical, await ArchiveAnchor());
            Assert.Equal(canonical, Assert.Single(await PublicLinksAsync()));

            await store.WithdrawAsync(source, "document", $"hatvp:parliament-references:{first.XmlFilename}:{firstDigest}", default);
            Assert.Empty(await PublicLinksAsync());
            Assert.Empty(await PublicProofsAsync());
        });

    [PostgreSqlFact]
    public Task SenatMandateWithdrawalPreservesTheDeclaredProfessionAndItsProof() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string actorId = "99999F";
            const string profession = "Relieuse d’art";
            const string filename = "export_sens.sql";
            const string actorLocator = filename + "#L10 (sen:99999F)";
            const string professionLocator = filename + "#L10 (sen:99999F:sendespro)";
            var digest = new string('a', 64);
            var document = new SourceDocument($"senat:{digest}", "Sénat", "Sénateurs et mandats", "export_sens.zip",
                SenatConnector.ExportUrl, "Sénateurs et mandats", "2026-03-03T08:00:00Z", "2026-03-02T08:00:00Z",
                filename, SenatConnector.License, digest);
            var actor = new SenatActor(actorId, "Ari", "Fictif", actorLocator, profession, professionLocator);
            var chamber = new SenatBody("senat", "Sénat", "SENAT", filename + "#elusen");
            var mandate = new SenatMandate("elusen:999991", actorId, chamber.ExternalId, chamber.Type, "Mandat de sénateur",
                new DateOnly(2023, 10, 2), null, new DateOnly(2023, 9, 24), "ACTIF", filename + "#L20 (elusen:999991)");
            var snapshot = new SenatSnapshot(document, [actor], [chamber], [mandate], [], Received: 1, Excluded: 0, Rejected: 0);
            var edition = SenatObservations.Map(snapshot) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["parliamentary_mandate"] = 1 }
            };

            var store = new SnapshotStore(dataSource);
            var result = await store.AcceptAsync(edition, default);
            Assert.Equal("accepted", result.Outcome);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);

            var person = await db.QuerySingleAsync<Guid>(
                "SELECT entity_id FROM read_model.identity WHERE source_entity_id = @key", new { key = $"senat:person:{actorId}" });
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var profileUrl = $"/api/canonical/entities/{person}";
            async Task<JsonElement[]> PositionsAsync() =>
                (await http.GetFromJsonAsync<JsonElement>($"{profileUrl}/positions")).GetProperty("items").EnumerateArray().ToArray();
            static string ProofUrl(JsonElement item) => $"/api/canonical/sources/{item.GetProperty("sourceReference").GetString()}";

            var positions = await PositionsAsync();
            Assert.Equal(2, positions.Length);
            var seat = Assert.Single(positions, item => item.GetProperty("positionKind").GetString() == "parliamentary_mandate");
            var declared = Assert.Single(positions, item => item.GetProperty("positionKind").GetString() == "declared_profession");
            Assert.Equal(mandate.Title, seat.GetProperty("title").GetString());
            var mandateProof = await http.GetFromJsonAsync<JsonElement>(ProofUrl(seat));
            Assert.Equal(mandate.Locator, mandateProof.GetProperty("locator").GetString());
            Assert.Equal("2023-09-24", mandateProof.GetProperty("electedAt").GetString());
            Assert.Equal("ACTIF", mandateProof.GetProperty("sourceStatus").GetString());

            await store.WithdrawAsync(edition.Source, "observation", "senat:position:elusen:999991:senat", default);
            using var withdrawnProof = await http.GetAsync(ProofUrl(seat));
            Assert.Equal(HttpStatusCode.NotFound, withdrawnProof.StatusCode);
            var profile = await http.GetFromJsonAsync<JsonElement>(profileUrl);
            Assert.Empty(profile.GetProperty("parliamentaryMandates").EnumerateArray());
            var entry = Assert.Single(profile.GetProperty("declaredProfessions").EnumerateArray());
            Assert.Equal(profession, entry.GetProperty("label").GetString());
            var remaining = Assert.Single(await PositionsAsync());
            Assert.Equal(JsonValueKind.Null, remaining.GetProperty("organizationId").ValueKind);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT employer_person_key IS NULL AND employer_position_key IS NULL
                FROM ingestion.position_observation WHERE position_kind = 'declared_profession'
                """));
            Assert.Equal(ProofUrl(declared), ProofUrl(remaining));
            Assert.Equal(ProofUrl(declared), ProofUrl(entry));
            var proof = await http.GetFromJsonAsync<JsonElement>(ProofUrl(entry));
            Assert.Equal(professionLocator, proof.GetProperty("locator").GetString());
            Assert.Equal(document.Url, proof.GetProperty("url").GetString());
            Assert.Equal("declaration", proof.GetProperty("nature").GetString());
        });

    [PostgreSqlFact]
    public Task SenateAgasWaitsForItsProjectedReferenceAndKeepsOnlyInternalWithdrawableMentions() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = SenatAgasConnector.Source;
            const string actorId = "99999F";
            const string filename = "export_sens.sql";
            var senateDigest = new string('a', 64);
            var document = new SourceDocument($"senat:{senateDigest}", "Sénat", "Sénateurs et mandats", "export_sens.zip",
                SenatConnector.ExportUrl, "Sénateurs et mandats", "2026-03-03T08:00:00Z", "2026-03-02T08:00:00Z",
                filename, SenatConnector.License, senateDigest);
            var actor = new SenatActor(actorId, "Ari", "Témoin-Exemple", filename + "#L10 (sen:99999F)", null, null);
            var chamber = new SenatBody("senat", "Sénat", "SENAT", filename + "#elusen");
            var mandate = new SenatMandate("elusen:999991", actorId, chamber.ExternalId, chamber.Type, "Mandat de sénateur",
                new DateOnly(2023, 10, 2), null, new DateOnly(2023, 9, 24), "ACTIF", filename + "#L20 (elusen:999991)");
            var senate = SenatObservations.Map(new SenatSnapshot(document, [actor], [chamber], [mandate], [],
                Received: 1, Excluded: 0, Rejected: 0)) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["parliamentary_mandate"] = 1 }
            };

            var employer = new SenatAgasEmployerCandidate(actorId,
                $"{SenatAgasConnector.DirectoryUrl}#select[name=senateurs]>option[value=_{actorId}]",
                actor.Locator, [mandate.Locator]);
            const string employerLabel = "M. TÉMOIN-EXEMPLE Ari";
            const string withdrawnName = "RIVAGE-TEST Noée";
            const string remainingName = "VERGER-TEST Léone";
            var agas = new SenatAgasSnapshot(new DateOnly(2026, 3, 6), new DateTimeOffset(2026, 3, 7, 8, 0, 0, TimeSpan.Zero),
                1, new string('b', 64), new string('c', 64), new string('d', 64), senateDigest,
                [
                    new SenatAgasRow(employerLabel, $"Mme {withdrawnName}", 1, 1) { EmployerCandidate = employer },
                    new SenatAgasRow(employerLabel, $"Mme {remainingName}", 1, 2) { EmployerCandidate = employer },
                    new SenatAgasRow("M. ABSENT-EXEMPLE Lou", "Mme PRAIRIE-TEST Alba", 1, 3)
                ]);

            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = senate with { Document = senate.Document with { Version = "export_sens.sql:mandates-v5" } };
            var senateResult = await store.AcceptAsync(earlier, default);
            var waiting = await SenatAgasReview.AcceptAsync(dataSource, agas, default);
            Assert.Equal("waiting", waiting.Outcome);
            Assert.Null(waiting.BatchId);
            Assert.False(await db.QuerySingleAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.batch WHERE source = @source)", new { source }));

            await projection.ProjectAsync(ObservationBatchAccepted.Create(senateResult.BatchId!.Value, senate.Source, senateResult.Revision), default);
            var accepted = await SenatAgasReview.AcceptAsync(dataSource, agas, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);

            var remapped = await store.AcceptAsync(senate, default);
            Assert.Equal("accepted", remapped.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(remapped.BatchId!.Value, senate.Source, remapped.Revision), default);
            var candidates = (await db.QueryAsync<(string OccurrenceId, string DisplayName)>("""
                SELECT occurrence_id, display_name FROM ingestion.current_senat_agas_candidate ORDER BY pdf_locator
                """)).AsList();
            Assert.Equal(new[] { withdrawnName, remainingName }, candidates.Select(candidate => candidate.DisplayName));
            Assert.Empty(await db.QueryAsync<long>("SELECT id FROM ingestion.observation WHERE batch_id = @BatchId", new { accepted.BatchId }));
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var publicDocument = await http.GetAsync($"/api/sources/{agas.DocumentId}");
            Assert.Equal(HttpStatusCode.NotFound, publicDocument.StatusCode);

            var occurrence = candidates[0].OccurrenceId;
            await store.WithdrawAsync(source, "observation", occurrence, default);
            Assert.Null(await db.QuerySingleAsync<string?>("""
                SELECT display_name FROM ingestion.senat_agas_candidate WHERE occurrence_id = @occurrence
                """, new { occurrence }));
            Assert.Equal(remainingName, await db.QuerySingleAsync<string>("SELECT display_name FROM ingestion.current_senat_agas_candidate"));

            var partial = agas with { PdfSha256 = new string('e', 64), Rows = [agas.Rows[0]], AcquiredAt = agas.AcquiredAt.AddMinutes(1) };
            await SenatAgasReview.AcceptAsync(dataSource, partial, default);
            var original = agas with { AcquiredAt = agas.AcquiredAt.AddMinutes(2) };
            var restored = await SenatAgasReview.AcceptAsync(dataSource, original, default);
            Assert.Equal(3, restored.Revision);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(restored.BatchId!.Value, source, restored.Revision), default);
            Assert.Equal(remainingName, await db.QuerySingleAsync<string>("SELECT display_name FROM ingestion.current_senat_agas_candidate"));
            Assert.Equal("unchanged", (await SenatAgasReview.AcceptAsync(dataSource, original, default)).Outcome);
        });

    [PostgreSqlFact]
    public Task AssembleeActorIdLinksArchiveMandatesUntilTheirActorProofIsWithdrawn() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string actorId = "PA999991";
            const string homonymId = "PA999992";
            const string currentTitle = "Députée";
            const string archiveTitle = "Mandat antérieur";
            const string current = AssembleeConnector.Source;
            const string archive = AssembleeConnector.ArchiveSource;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var actor = new AssembleeActor(actorId, "Camille", "Exemple", "json/acteur/PA999991.json#$.acteur.etatCivil.ident", null, null);
            var homonym = actor with { ExternalId = homonymId, Locator = "json/acteur/PA999992.json#$.acteur.etatCivil.ident" };
            var chamber = new AssembleeBody("PO999991", "Assemblée nationale", "ASSEMBLEE", "json/organe/PO999991.json#$.organe");
            var seat = new AssembleeMandate("PM999991", actorId, chamber.ExternalId, chamber.Type, currentTitle,
                new DateOnly(2024, 7, 8), null, null, actor.Locator + "#mandat");
            var previousSeat = seat with
            {
                ExternalId = "PM999992",
                Title = archiveTitle,
                StartsAt = new DateOnly(2017, 6, 21),
                EndsAt = new DateOnly(2022, 6, 21)
            };

            async Task PublishAsync(string source, char digest, AssembleeActor[] actors, AssembleeMandate mandate)
            {
                var filename = $"{source}.json.zip";
                var document = new SourceDocument(source, "Assemblée nationale", "Mandats et organes", filename,
                    source == current ? AssembleeConnector.ExportUrl : AssembleeConnector.ArchiveUrl,
                    "Mandats et organes", "2026-03-03T08:00:00Z", null, filename,
                    "Licence ouverte Etalab", new string(digest, 64));
                var snapshot = new AssembleeSnapshot(document, actors, [chamber], [mandate], [],
                    Received: 1, Excluded: 0, Rejected: 0, VersionUpdatedAt: "2026-03-02T08:00:00Z");
                var edition = AssembleeObservations.Map(snapshot, source) with
                {
                    MinimumCoverage = new Dictionary<string, int> { ["person"] = 1, ["position"] = 1 }
                };
                var result = await store.AcceptAsync(edition, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
            }

            await PublishAsync(archive, 'a', [actor with { GivenName = "Camille Anne" }, homonym], previousSeat);
            await PublishAsync(current, 'b', [actor], seat);
            Task<Guid> PersonIdAsync(string source, string pa) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'person' AND source_entity_id = @key
                """, new { source, key = $"assemblee:person:{pa}" });
            var canonical = await PersonIdAsync(current, actorId);
            var alias = await PersonIdAsync(archive, actorId);
            var other = await PersonIdAsync(archive, homonymId);
            Task<(Guid Claimant, Guid Subject, string Reference, string State)> DecisionAsync() =>
                db.QuerySingleAsync<(Guid, Guid, string, string)>("""
                    SELECT claimant_id, subject_id, reference_id, state FROM knowledge.identity_candidate
                    WHERE method = 'exact_provider_id' AND rule_version = 1
                    """);
            Assert.Equal((canonical, alias, $"assemblee:person:{actorId}", "confirmed"), await DecisionAsync());

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string entities = "/api/canonical/entities";
            var profileUrl = $"{entities}/{canonical}";
            async Task<JsonElement[]> PositionsAsync() =>
                (await http.GetFromJsonAsync<JsonElement>($"{profileUrl}/positions")).GetProperty("items").EnumerateArray().ToArray();
            static string ProofUrl(JsonElement item) => $"/api/canonical/sources/{item.GetProperty("sourceReference").GetString()}";

            Assert.Equal(canonical, (await http.GetFromJsonAsync<JsonElement>($"{entities}/{alias}")).GetProperty("id").GetGuid());
            Assert.Equal(other, (await http.GetFromJsonAsync<JsonElement>($"{entities}/{other}")).GetProperty("id").GetGuid());
            var positions = await PositionsAsync();
            Assert.Equal(2, positions.Length);
            var currentProof = ProofUrl(Assert.Single(positions, item => item.GetProperty("title").GetString() == currentTitle));
            var archiveProof = ProofUrl(Assert.Single(positions, item => item.GetProperty("title").GetString() == archiveTitle));

            var personPath = $"/api/persons/assemblee:person:{actorId}";
            var combined = $"/api/persons/canonical:person:assemblee:person:{actorId}";
            var chamberPath = $"/api/organizations/assemblee:org:{chamber.ExternalId}/career";
            var historical = await http.GetFromJsonAsync<JsonElement>(personPath);
            Assert.Equal("Camille Exemple", historical.GetProperty("name").GetString());
            Assert.Equal(2, historical.GetProperty("positions").GetArrayLength());
            Assert.Equal(2, (await http.GetFromJsonAsync<JsonElement>(chamberPath)).GetProperty("items").GetArrayLength());
            Assert.Equal(canonical, (await http.GetFromJsonAsync<JsonElement>(combined)).GetProperty("canonicalId").GetGuid());

            await store.WithdrawAsync(archive, "observation", actorId, default);
            Assert.Equal((canonical, alias, $"assemblee:person:{actorId}", "superseded"), await DecisionAsync());
            var resolved = await http.GetFromJsonAsync<JsonElement>($"{entities}/resolve?kind=person&sourceId=assemblee:person:{actorId}");
            Assert.Equal(canonical, resolved.GetProperty("id").GetGuid());
            Assert.Equal(currentProof, ProofUrl(Assert.Single(await PositionsAsync())));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(combined)).StatusCode);
            var remaining = (await http.GetFromJsonAsync<JsonElement>(personPath)).GetProperty("positions");
            Assert.Equal(currentTitle, Assert.Single(remaining.EnumerateArray()).GetProperty("title").GetString());
            using var withdrawnAlias = await http.GetAsync($"{entities}/{alias}");
            Assert.Equal(HttpStatusCode.NotFound, withdrawnAlias.StatusCode);
            using var removed = await http.GetAsync(archiveProof);
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
            using var retained = await http.GetAsync(currentProof);
            Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
        });

    [PostgreSqlFact]
    public Task WithdrawingOneSignatureKeepsTheAmendmentAndOtherSignatoriesPublic() =>
        WithDatabase(async (dataSource, _) =>
        {
            const string source = AmendmentsConnector.AssembleeSource;
            const string key = "AMANR5L17TEST1";
            var file = new SourceDocument("edition", "Assemblée nationale", "Amendements", "Amendements.json.zip",
                AmendmentsConnector.AssembleeUrl, "Amendements", "2026-03-02T08:00:00Z", null, "Amendements.json.zip",
                "Licence ouverte", new string('a', 64));
            var act = new ParliamentaryAmendment(file, key, "T1", "3", new DateOnly(2026, 3, 1),
                "Adopté", "https://example.test/3", "texte/3", [
                    new("PA1", "auteur", "texte/3/auteur"), new("PA2", "cosignataire", "texte/3/cosignataires/0")
                ]);
            var store = await PublishAmendment(dataSource, source, act);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string list = "/api/canonical/amendments";
            const string authors = $"{list}/{source}/{key}/authors";
            var page = await http.GetFromJsonAsync<JsonElement>(authors + "?limit=1");
            var first = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal("auteur", first.GetProperty("role").GetString());
            var proof = $"/api/canonical/sources/{first.GetProperty("sourceReference").GetString()}";
            var evidence = await http.GetFromJsonAsync<JsonElement>(proof);
            Assert.Equal(2, evidence.GetProperty("locators").GetArrayLength());

            await store.WithdrawAsync(source, "observation", first.GetProperty("observationKey").GetString()!, default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
            var next = $"{authors}?after=assemblee:person:PA1&edition={page.GetProperty("edition").GetString()}";
            Assert.Equal(HttpStatusCode.Conflict, (await http.GetAsync(next)).StatusCode);
            var remaining = await http.GetFromJsonAsync<JsonElement>(authors);
            Assert.Equal("cosignataire", Assert.Single(remaining.GetProperty("items").EnumerateArray()).GetProperty("role").GetString());
            var acts = await http.GetFromJsonAsync<JsonElement>(list + "?year=2026&text=T1");
            Assert.Equal(key, Assert.Single(acts.GetProperty("items").EnumerateArray()).GetProperty("observationKey").GetString());
        });

    [PostgreSqlFact]
    public Task SenateAmendmentRetiresWithItsOriginalFilingAfterRectification() =>
        WithDatabase(async (dataSource, _) =>
        {
            const string source = AmendmentsConnector.SenatSource;
            var file = new SourceDocument("edition", "Sénat", "AMELI", "ameli.zip", AmendmentsConnector.SenatUrl,
                "Amendements", "2026-03-02T08:00:00Z", null, AmendmentsConnector.AmeliEntry, "Licence ouverte", new string('a', 64));
            var act = new ParliamentaryAmendment(file, "52", "42", "7", new DateOnly(2026, 3, 1),
                "Adopté", "https://example.test/7", "amd:52; amd:51", [new("12345A", "cosignataire", "amdsen:52", 3)], ["51", "52"]);
            var store = await PublishAmendment(dataSource, source, act);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string url = $"/api/canonical/amendments/{source}/42:7";
            var detail = await http.GetFromJsonAsync<JsonElement>(url);
            Assert.Equal("52", detail.GetProperty("providerId").GetString());
            var authors = await http.GetFromJsonAsync<JsonElement>(url + "/authors");
            var author = Assert.Single(authors.GetProperty("items").EnumerateArray());
            Assert.Equal(3, author.GetProperty("providerRank").GetInt32());
            var proof = $"/api/canonical/sources/{author.GetProperty("sourceReference").GetString()}";
            var evidence = await http.GetFromJsonAsync<JsonElement>(proof);
            Assert.Equal(act.Locator, evidence.GetProperty("locators")[0].GetString());
            var archive = await http.GetFromJsonAsync<JsonElement>($"/api/sources/{source}:{file.Sha256}");
            Assert.Equal(archive.GetProperty("updatedAt").GetDateTimeOffset(), archive.GetProperty("publishedAt").GetDateTimeOffset());

            await store.WithdrawAsync(source, "observation", "51", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
        });

    private static async Task<SnapshotStore> PublishAmendment(NpgsqlDataSource dataSource, string source, ParliamentaryAmendment act)
    {
        await using var cursor = new[] { act }.ToAsyncEnumerable().GetAsyncEnumerator();
        Assert.True(await cursor.MoveNextAsync());
        var store = new SnapshotStore(dataSource);
        var document = Edition(1, 'a').Document with
        {
            ExternalId = $"archive:{source}:2026",
            Url = act.Document.Url,
            ProviderUpdatedAt = DateTimeOffset.UtcNow
        };
        var accepted = await store.AcceptAsync(new(source, document, [], 0, 0,
            new Dictionary<string, int> { ["amendment"] = 1 }), default, amendments: cursor, scope: "2026");
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        return store;
    }

    private static async Task PublishBallot(NpgsqlDataSource dataSource, string source, ParliamentaryBallot ballot)
    {
        await using var cursor = new[] { ballot }.ToAsyncEnumerable().GetAsyncEnumerator();
        Assert.True(await cursor.MoveNextAsync());
        var document = Edition(1, 'a').Document with { ExternalId = "archive:" + source, Url = ballot.Document.Url };
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(new(source, document, [], 0, 0,
            new Dictionary<string, int> { ["ballot"] = 1, ["vote"] = ballot.Votes.Count }), default, cursor);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }

    [PostgreSqlFact]
    public Task WithdrawingAnUnmatchedVoteKeepsTheBallotAndOtherVotesPublic() =>
        WithDatabase(async (dataSource, _) =>
        {
            const string source = AssembleeVotes.Source;
            const string key = "VTANR5L17V2";
            var file = new SourceDocument("edition", "Assemblée nationale", "Scrutins", "Scrutins.json.zip",
                AssembleeConnector.VotesUrl, "Scrutins", "2026-03-03T08:00:00Z", null, "Scrutins.json.zip",
                "Licence ouverte", new string('a', 64));
            var ballot = new ParliamentaryBallot(file, key, "2", "Scrutin public", new DateOnly(2026, 3, 1),
                "adopté", "scrutin", [
                    new("PA1", "pour", "PM1", true, null, null, null, "scrutin/pours/1"),
                    new("PA2", "non-votant", "PM2", false, null, null, "P", "scrutin/nonVotants/1")
                ], "2026-03-02T08:00:00Z");
            var store = new SnapshotStore(dataSource);
            await PublishBallot(dataSource, source, ballot);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string url = $"/api/canonical/ballots/{source}/{key}/votes";
            var page = await http.GetFromJsonAsync<JsonElement>(url + "?limit=1");
            var vote = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, vote.GetProperty("personId").ValueKind);
            Assert.True(vote.GetProperty("byDelegation").GetBoolean());
            var proof = $"/api/canonical/sources/{vote.GetProperty("sourceReference").GetString()}";
            var evidence = await http.GetFromJsonAsync<JsonElement>(proof);
            Assert.Equal(2, evidence.GetProperty("locators").GetArrayLength());

            await store.WithdrawAsync(source, "observation", $"{source}:attribution:{key}:PA1", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
            var next = $"{url}?after=assemblee:person:PA1&edition={page.GetProperty("edition").GetString()}";
            Assert.Equal(HttpStatusCode.Conflict, (await http.GetAsync(next)).StatusCode);
            var remaining = await http.GetFromJsonAsync<JsonElement>(url);
            var other = Assert.Single(remaining.GetProperty("items").EnumerateArray());
            Assert.Equal("non-votant", other.GetProperty("position").GetString());
            Assert.Equal("P", other.GetProperty("reasonCode").GetString());
        });


    [PostgreSqlFact]
    public Task SenateVoteKeepsItsPublishedStatusUntilTheDelegatorIsWithdrawn() =>
        WithDatabase(async (dataSource, _) =>
        {
            const string source = SenatVotes.Source;
            const string key = "2025-2";
            var file = new SourceDocument("edition", "Sénat", "Scrutins", "dosleg.sql", SenatConnector.VotesUrl,
                "Scrutins", "2026-03-03T08:00:00Z", null, "dosleg.sql", "Licence ouverte", new string('a', 64));
            var ballot = new ParliamentaryBallot(file, key, "2", "Scrutin public", new DateOnly(2026, 3, 1),
                "adopté", "scr/2", [
                    new("00001A", "pour", null, null, "00002B", "Président de séance", null, "votsen/2"),
                    new("00003C", "contre", null, null, null, "Sans statut", null, "votsen/3")
                ], "2026-03-02T08:00:00Z");
            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync(SenatConnector.Source, "observation", "00003C", default);
            await PublishBallot(dataSource, source, ballot);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string url = $"/api/canonical/ballots/{source}/{key}/votes";
            var page = await http.GetFromJsonAsync<JsonElement>(url);
            var vote = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal("calculated_from_published_tally", vote.GetProperty("resultBasis").GetString());
            Assert.Equal("Président de séance", vote.GetProperty("sourceStatus").GetString());
            Assert.Equal("senat:person:00002B", vote.GetProperty("delegatorKey").GetString());
            Assert.Equal(JsonValueKind.Null, vote.GetProperty("mandateId").ValueKind);
            Assert.Equal(JsonValueKind.Null, vote.GetProperty("byDelegation").ValueKind);
            var proof = $"/api/canonical/sources/{vote.GetProperty("sourceReference").GetString()}";
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(proof)).StatusCode);

            await store.WithdrawAsync(SenatConnector.Source, "observation", "00002B", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(url)).GetProperty("items").EnumerateArray());
        });
    private static async Task AssertReplayAsync(NpgsqlConnection db, IdentityProjection projection, string source)
    {
        const string rows = """
            SELECT i::text FROM read_model.projected_identity i WHERE source = @source
            UNION ALL SELECT p::text FROM read_model.projected_position p WHERE source = @source
            UNION ALL SELECT r::text FROM read_model.projected_relationship r WHERE source = @source
            UNION ALL SELECT e::text FROM read_model.graph_edge e WHERE source = @source
            ORDER BY 1
            """;
        var before = await db.QueryAsync<string>(rows, new { source });
        Assert.NotEmpty(before);
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Equal(before, await db.QueryAsync<string>(rows, new { source }));
    }

    private static async Task<(Guid First, Guid Second, string Source)> ProjectColleaguesAsync(
        SnapshotStore store, NpgsqlDataSource dataSource, NpgsqlConnection db)
    {
        var edition = Edition(1, 'a');
        var person = edition.Observations.OfType<PersonObservation>().Single();
        var role = edition.Observations.OfType<PositionObservation>().Single();
        var colleague = person with { Evidence = person.Evidence with { ExternalId = "colleague" }, SourceEntityId = "c", GivenName = "Noa" };
        var other = role with { Evidence = role.Evidence with { ExternalId = "second" }, PersonKey = "c", Title = "Conseil" };
        var result = await store.AcceptAsync(edition with { Observations = [.. edition.Observations, colleague, other], Received = 2 }, default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source, result.Revision), default);
        var people = (await db.QueryAsync<(string Title, Guid Person)>("SELECT title, from_id FROM read_model.graph_edge"))
            .ToDictionary(item => item.Title, item => item.Person);
        return (people["Direction"], people["Conseil"], edition.Source);
    }

    private static ObservationSnapshot Edition(int day, char digest, string? documentKey = null)
    {
        var date = new DateOnly(2026, 1, day);
        var document = new ObservationDocument("directory", $"edition-{day}", "Test", "Annuaire",
            "https://example.test/directory", "Test", DateTimeOffset.UtcNow, date, new string(digest, 64));
        ObservationEvidence Evidence(string id) => new(id, "page 1", "official_record", date, []);
        return new("directory", document,
            [
                new PersonObservation(Evidence("person"), "p", "Camille", "Exemple"),
                new OrganizationObservation(Evidence("office"), "o", "Service", "administrative_service", "public", null, [], []),
                new PositionObservation(Evidence("role") with { DocumentAliases = documentKey is null ? null : [documentKey] },
                    "p", "o", "Direction", "administrative_assignment", "observed_current")
            ], 1, 0, new Dictionary<string, int> { ["position"] = 1 });
    }
}
