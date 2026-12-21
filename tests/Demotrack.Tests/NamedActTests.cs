using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class NamedActTests
{
    private static readonly ActIdentifier Earlier = new("autorite", "42", new DateOnly(2024, 1, 15));
    private static readonly ActIdentifier Later = new("commission", "7", new DateOnly(2024, 3, 10));

    [PostgreSqlFact]
    public Task EitherArrivalOrderPublishesTheSameProofAndWithdrawalFollowsEachEndpoint() =>
        CheckPairAsync(citingFirst: false);

    [PostgreSqlFact]
    public Task APreviousCitationCanWaitForItsActAndAnIndependentAnchorCanDisputeIt() =>
        CheckPairAsync(citingFirst: true);

    [PostgreSqlFact]
    public Task PendingCitationRecheckRestoresTheLinkOnItsPublishedEvidenceWithoutAnotherImport() =>
        CheckPendingCitationRecheckAsync(scoped: false);

    [PostgreSqlFact]
    public Task PendingCitationRecheckRestoresTheLinkInAScopedEditionWithoutReadmittingWithdrawnEvidence() =>
        CheckPendingCitationRecheckAsync(scoped: true);

    [PostgreSqlFact]
    public Task PendingCitationRecheckWithoutItsEditionRetainsItsPeersUntilThePiecesArrive() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var input = Publication("registre", 'a', new NamedAct(Earlier, "subject", []));
            var accepted = await store.AcceptAsync(input, default);
            Assert.Equal("accepted", accepted.Outcome);
            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(
                accepted.BatchId!.Value, input.Source, accepted.Revision), default);
            var peer = await db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = @source",
                new { source = input.Source });
            const string scope = "missing:edition";
            await db.ExecuteAsync("""
                INSERT INTO knowledge.named_document_citation_recheck (source, scope, changed_peers)
                VALUES (@source, @scope, ARRAY[@peer])
                ON CONFLICT (source, scope, capture_id) DO UPDATE SET changed_peers = ARRAY[@peer], attempts = 0,
                    next_attempt_at = now(), failed_at = NULL
                """, new { source = input.Source, scope, peer });

            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            Assert.True(await rechecks.CitationsAsync(default));
            var request = await db.QuerySingleAsync<(int Attempts, bool Deferred, Guid[] Peers)>("""
                SELECT attempts, next_attempt_at > now() AND failed_at IS NULL, changed_peers
                FROM knowledge.named_document_citation_recheck
                WHERE source = @source AND scope = @scope AND capture_id IS NULL
                """, new { source = input.Source, scope });
            Assert.Equal(0, request.Attempts);
            Assert.True(request.Deferred);
            Assert.Equal([peer], request.Peers);
            Assert.False(await rechecks.CitationsAsync(default));
        });

    private static Task CheckPendingCitationRecheckAsync(bool scoped) =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = Publication("registre", 'a', new NamedAct(Earlier, "subject", []));
            var later = Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier])) with { Overlapping = scoped };
            const string edition = "edition:rapport";
            foreach (var input in new[] { earlier, later })
            {
                var accepted = await store.AcceptAsync(input, default, scope: input.Overlapping ? edition : "");
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision), default);
            }
            var link = Assert.Single(await Links());

            // The evidence remains published; only the derived confirmation is missing.
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.identity_candidate SET state = 'superseded'
                WHERE method = 'named_document_citation' AND rule_version = 1 AND state = 'confirmed'
                """));
            Assert.Empty(await Links());
            var imports = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch");
            var batch = await db.QuerySingleAsync<Guid>("SELECT id FROM ingestion.batch WHERE source = @source",
                new { source = later.Source });
            var scope = scoped ? edition : $"batch:{batch:D}";
            var key = new { source = later.Source, scope, captureId = scoped ? (Guid?)null : batch };
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.named_document_citation_recheck
                    WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId)
                """, key));

            // An undelivered, unrelated act must not delay this citation.
            var unrelated = Publication("tiers", 'f', new NamedAct(Earlier with { Number = "98" }, "subject", []));
            Assert.Equal("accepted", (await store.AcceptAsync(unrelated, default)).Outcome);
            imports++;
            var before = await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'named_document_citation'
                """);

            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            await db.ExecuteAsync("""
                ALTER TABLE knowledge.identity_candidate ADD CONSTRAINT test_recheck_failure
                CHECK (method <> 'named_document_citation' OR state <> 'confirmed') NOT VALID
                """);
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Empty(await Links());
            Assert.Equal(before, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'named_document_citation'
                """));
            Assert.Equal((1, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, failed_at IS NULL AND next_attempt_at > now()
                FROM knowledge.named_document_citation_recheck
                WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId
                """, key));
            Assert.False(await rechecks.CitationsAsync(default));

            await db.ExecuteAsync("""
                ALTER TABLE knowledge.identity_candidate DROP CONSTRAINT test_recheck_failure;
                UPDATE knowledge.named_document_citation_recheck SET next_attempt_at = now()
                WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId
                """, key);
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Equal(link, Assert.Single(await Links()));
            var transitions = await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'named_document_citation'
                """);
            Assert.False(await rechecks.CitationsAsync(default));
            await EnqueueAsync();
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Equal(link, Assert.Single(await Links()));
            Assert.Equal(transitions, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'named_document_citation'
                """));
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.named_document_citation_recheck
                    WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId)
                """, key));
            Assert.False(await rechecks.CitationsAsync(default));
            Assert.Equal(imports, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));

            await store.WithdrawAsync(earlier.Source, "document", earlier.Document.ExternalId, default);
            Assert.Empty(await Links());
            await EnqueueAsync();
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Empty(await Links());
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.named_document_citation_recheck
                    WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId)
                """, key));

            // A new witness of the cited act does affect this scope.
            var pending = Publication("temoin", 'e', new NamedAct(Earlier, "subject", []));
            Assert.Equal("accepted", (await store.AcceptAsync(pending, default)).Outcome);
            await EnqueueAsync();
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Equal((0, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, next_attempt_at > now() AND failed_at IS NULL
                FROM knowledge.named_document_citation_recheck
                WHERE source = @source AND scope = @scope AND capture_id IS NOT DISTINCT FROM @captureId
                """, key));
            Assert.Empty(await Links());

            Task<IEnumerable<(Guid, Guid, string)>> Links() => db.QueryAsync<(Guid, Guid, string)>("""
                SELECT canonical_id, alias_id, reference_id FROM read_model.cited_identity
                WHERE method = 'named_document_citation'
                """);

            Task EnqueueAsync() => db.ExecuteAsync("""
                INSERT INTO knowledge.named_document_citation_recheck (source, scope, capture_id) VALUES (@source, @scope, @captureId)
                ON CONFLICT (source, scope, capture_id) DO UPDATE SET next_attempt_at = now(), failed_at = NULL, attempts = 0
                """, key);
        });

    [PostgreSqlFact]
    public Task IndependentSourcesSharingAnEditionDoNotShareCitationRetries() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            const string scope = "edition:shared";
            const string sourceA = "rapport-a";
            const string sourceB = "rapport-b";
            var earlierB = Earlier with { Number = "43" };
            var laterB = Later with { Number = "8" };
            await projection.ProjectAsync(await Accept(Publication("registre-a", 'a', new NamedAct(Earlier, "subject", []))), default);
            await projection.ProjectAsync(await Accept(OtherHolder("registre-b", 'b', new NamedAct(earlierB, "subject", []))), default);
            await projection.ProjectAsync(await Accept(Publication(sourceA, 'c', new NamedAct(Later, "subject", [Earlier])), scope), default);
            await projection.ProjectAsync(await Accept(OtherHolder(sourceB, 'd', new NamedAct(laterB, "subject", [earlierB])), scope), default);
            Assert.Equal([Earlier.Key, earlierB.Key], await Links());
            Assert.Equal([sourceA, sourceB], await Requests());

            // Recreate both confirmations from their admitted evidence, failing B first.
            Assert.Equal(2, await db.ExecuteAsync("""
                UPDATE knowledge.identity_candidate SET state = 'superseded'
                WHERE method = 'named_document_citation' AND rule_version = 1 AND state = 'confirmed'
                """));
            await db.ExecuteAsync("""
                ALTER TABLE knowledge.identity_candidate ADD CONSTRAINT test_recheck_failure
                CHECK (method <> 'named_document_citation' OR state <> 'confirmed') NOT VALID
                """);
            await DueB();
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Empty(await Links());
            var retry = await RetryB();
            Assert.Equal(1, retry.Attempts);
            Assert.True(retry.Deferred);
            Assert.Equal([sourceA, sourceB], await Requests());
            await db.ExecuteAsync("ALTER TABLE knowledge.identity_candidate DROP CONSTRAINT test_recheck_failure");

            // A second edition attests B's citing holder and act without creating a new citation.
            var copyB = OtherHolder(sourceB, 'e', new NamedAct(laterB, "subject", []));
            copyB = copyB with { Document = copyB.Document with { ExternalId = "copie", Url = "https://example.test/copie-b" } };
            var nextB = await Accept(copyB, "edition:copy-b");
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Equal([Earlier.Key], await Links());
            Assert.Equal([sourceB], await Requests());
            Assert.Equal(retry, await RetryB());

            await DueB();
            Assert.True(await rechecks.CitationsAsync(default));
            var pending = await RetryB();
            Assert.Equal(retry.Id, pending.Id);
            Assert.Equal(retry.Attempts, pending.Attempts);
            Assert.True(pending.Deferred);
            Assert.Equal([Earlier.Key], await Links());

            await projection.ProjectAsync(nextB, default);
            Assert.True(await rechecks.CitationsAsync(default));
            Assert.Equal([Earlier.Key, earlierB.Key], await Links());
            Assert.Empty(await Requests());
            Assert.False(await rechecks.CitationsAsync(default));

            async Task<ObservationBatchAccepted> Accept(ObservationSnapshot input, string publicationScope = "")
            {
                var accepted = await store.AcceptAsync(input with { Overlapping = publicationScope != "" }, default, scope: publicationScope);
                Assert.Equal("accepted", accepted.Outcome);
                return ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision);
            }

            static ObservationSnapshot OtherHolder(string source, char digest, NamedAct act)
            {
                var input = Publication(source, digest, act);
                var person = Assert.IsType<PersonObservation>(Assert.Single(input.Observations));
                return input with { Observations = [person with { GivenName = "Dominique" }] };
            }

            Task<IEnumerable<string>> Links() => db.QueryAsync<string>("""
                SELECT reference_id FROM read_model.cited_identity
                WHERE method = 'named_document_citation' ORDER BY reference_id
                """);

            Task<IEnumerable<string>> Requests() => db.QueryAsync<string>("""
                SELECT source FROM knowledge.named_document_citation_recheck
                WHERE scope = @scope AND capture_id IS NULL ORDER BY source
                """, new { scope });

            Task<(long Id, int Attempts, DateTime Deadline, bool Deferred)> RetryB() =>
                db.QuerySingleAsync<(long, int, DateTime, bool)>("""
                    SELECT request_id, attempts, next_attempt_at, next_attempt_at > now() AND failed_at IS NULL
                    FROM knowledge.named_document_citation_recheck
                    WHERE source = @sourceB AND scope = @scope AND capture_id IS NULL
                    """, new { sourceB, scope });

            Task DueB() => db.ExecuteAsync("""
                UPDATE knowledge.named_document_citation_recheck SET next_attempt_at = '-infinity'
                WHERE source = @sourceB AND scope = @scope AND capture_id IS NULL
                """, new { sourceB, scope });
        });

    [PostgreSqlFact]
    public Task ANameAloneAnUnqualifiedPointerAndTwoPossibleHoldersCannotResolveTheCitation() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var reference = new NamedAct(Earlier, "subject", []);
            await Publish(Publication("registre", '1', reference));
            await Publish(Publication("autre", '2', new NamedAct(Later, "subject",
                [Earlier with { Authority = "autre" }])));
            var ordinary = Publication("homonyme", '3', new NamedAct(Later with { Number = "8" }, "subject", []));
            var person = Assert.IsType<PersonObservation>(Assert.Single(ordinary.Observations));
            await Publish(ordinary with
            {
                Observations = [person with { Evidence = person.Evidence with { References = [Earlier.Key] } }]
            });
            await Publish(Publication("concurrent", '4', reference));
            await Publish(Publication("rapport", '5', new NamedAct(Later with { Number = "9" }, "subject", [Earlier])));
            Assert.Empty(await Links());
            await store.WithdrawAsync("concurrent", "observation", "person", default);
            Assert.Equal(["rapport"], await Links());

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }

            Task<IEnumerable<string>> Links() => db.QueryAsync<string>("""
                SELECT i.source FROM read_model.cited_identity c JOIN knowledge.identity i ON i.id = c.alias_id
                WHERE method = 'named_document_citation'
                """);
        });

    [PostgreSqlFact]
    public Task ReindexingAReplacedSnapshotDoesNotReadmitItsPreviousAct() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var original = Publication("registre", 'a', new NamedAct(Earlier, "subject", []));
            var correction = Publication("registre", 'b', null);
            await Publish(original);
            await Publish(correction);
            await db.ExecuteAsync("SELECT knowledge.index_named_acts(NULL)");
            await Publish(Publication("rapport", 'c', new NamedAct(Later, "subject", [Earlier])));
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.identity_candidate
                               WHERE method = 'named_document_citation' AND state = 'confirmed')
                """));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM ingestion.named_act WHERE act_id = @key", new { key = Earlier.Key }));

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }
        });

    [PostgreSqlFact]
    public Task ACompetingAnchorAlreadyPresentCannotReverseTheDirectionOfACitation() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            foreach (var input in new[]
            {
                Publication("annuaire", 'c', null, registration: new PersonRegistration("annuaire", "88", IsPrimary: true)),
                Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier]), registration: new PersonRegistration("annuaire", "88", IsPrimary: false)),
                Publication("registre", 'a', new NamedAct(Earlier, "subject", []))
            })
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }
            Assert.Equal("ambiguous", await db.QuerySingleAsync<string>(
                "SELECT state FROM knowledge.identity_candidate WHERE method = 'named_document_citation'"));
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM read_model.cited_identity WHERE method = 'named_document_citation')
                """));
        });

    [PostgreSqlFact]
    public Task DistinctObservationsOfTheSameIdentityRemainIndependentCitedPieces() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var act = new NamedAct(Earlier, "subject", []);
            var first = Publication("registre", 'a', act) with { Overlapping = true };
            var second = Publication("registre", 'c', act) with { Overlapping = true };
            second = second with { Document = second.Document with { ExternalId = "copie", Url = "https://example.test/copie" } };
            var citing = Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier]));
            foreach (var input in new[] { first, citing, second })
            {
                var result = await store.AcceptAsync(input, default, scope: input.Overlapping ? input.Document.ExternalId : "");
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }
            var root = await db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = 'registre'");
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Assert.Equal(new[] { first.Document.Sha256, second.Document.Sha256 }, await CitationHashes());
            await store.WithdrawAsync(first.Source, "document", first.Document.ExternalId, default);
            Assert.Equal([second.Document.Sha256], await CitationHashes());
            Assert.True(await projection.RebuildAsync(first.Source, default));
            Assert.Equal([second.Document.Sha256], await CitationHashes());

            async Task<string[]> CitationHashes()
            {
                var profile = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{root}/identity");
                return profile.GetProperty("links").EnumerateArray().Select(link => Assert.Single(
                        link.GetProperty("sources").EnumerateArray(), piece => piece.GetProperty("dataset").GetString() == first.Source)
                    .GetProperty("sha256").GetString()!).Order().ToArray();
            }
        });

    [PostgreSqlFact]
    public Task EitherSupportingActCanBeWithdrawnWithoutLosingItsCorroboratedHolder() =>
        CheckCorroborationAsync(citingFirst: false, withdrawPrimary: false);

    [PostgreSqlFact]
    public Task ReversingDeliveryAndWithdrawingThePreferredHolderPreservesTheOtherCitation() =>
        CheckCorroborationAsync(citingFirst: true, withdrawPrimary: true);

    private static Task CheckCorroborationAsync(bool citingFirst, bool withdrawPrimary) =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var target = new NamedAct(Earlier, "subject", []);
            var primary = Publication("annuaire", 'a', target, registration: new PersonRegistration("annuaire", "88", IsPrimary: true));
            var corroboration = Publication("registre", 'c', target, registration: new PersonRegistration("annuaire", "88", IsPrimary: false));
            var citing = Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier]));
            var publications = new[] { primary, citing, corroboration };
            var delivered = 0;
            foreach (var input in citingFirst ? publications.Reverse() : publications)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
                if (++delivered == 2)
                    Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                        SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'
                        """));
            }

            var observations = (await db.QueryAsync<(string Source, Guid Id, long Observation)>("""
                SELECT registered.source, registered.id, proof.observation_id
                FROM knowledge.identity registered JOIN knowledge.identity_evidence proof ON registered.id = proof.entity_id
                """)).ToDictionary(piece => piece.Source);
            var primaryId = observations[primary.Source].Id;
            var citingId = observations[citing.Source].Id;
            var citingObservation = observations[citing.Source].Observation;
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.identified_person_link WHERE canonical_id = @primaryId
                """, new { primaryId }));

            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var paths = await CheckPublicProof(primaryId, primary, corroboration);
            foreach (var input in citingFirst ? publications : publications.Reverse())
                Assert.True(await projection.RebuildAsync(input.Source, default));
            Assert.Equal(paths, await CheckPublicProof(primaryId, primary, corroboration));

            var removed = withdrawPrimary ? primary : corroboration;
            var remaining = withdrawPrimary ? corroboration : primary;
            await store.WithdrawAsync(removed.Source, "document", removed.Document.ExternalId, default);
            var remainingRoot = observations[remaining.Source].Id;
            var remainingPaths = await CheckPublicProof(remainingRoot, remaining);
            Assert.Equal("superseded", await LastState(removed));
            Assert.Equal("confirmed", await LastState(remaining));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(paths[removed.Source])).StatusCode);
            Assert.Equal(paths[remaining.Source], remainingPaths[remaining.Source]);

            foreach (var input in citingFirst ? publications.Reverse() : publications)
                Assert.True(await projection.RebuildAsync(input.Source, default));
            Assert.Equal(remainingPaths, await CheckPublicProof(remainingRoot, remaining));

            await store.WithdrawAsync(remaining.Source, "document", remaining.Document.ExternalId, default);
            Assert.Equal("superseded", await LastState(remaining));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'
                """));
            foreach (var input in citingFirst ? publications : publications.Reverse())
                Assert.True(await projection.RebuildAsync(input.Source, default));
            var unlinked = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{citingId}/identity");
            Assert.Equal(citingId, unlinked.GetProperty("canonicalId").GetGuid());
            Assert.Empty(unlinked.GetProperty("links").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/persons/{citingId}/verified-identity")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(remainingPaths[remaining.Source])).StatusCode);

            async Task<string> LastState(ObservationSnapshot input) => await db.QuerySingleAsync<string>("""
                SELECT current_state FROM knowledge.identity_resolution_transition
                WHERE method = 'named_document_citation' AND claim_observation_id = @observation
                  AND decision_observation_id = @citingObservation
                ORDER BY id DESC LIMIT 1
                """, new { observation = observations[input.Source].Observation, citingObservation });

            async Task<Dictionary<string, string>> CheckPublicProof(Guid root, params ObservationSnapshot[] supports)
            {
                var expectedIds = supports.Select(input => observations[input.Source].Observation).Order().ToArray();
                Assert.Equal(expectedIds, await db.QueryAsync<long>("""
                    SELECT claim_observation_id FROM knowledge.identity_candidate
                    WHERE method = 'named_document_citation' AND state = 'confirmed'
                      AND claimant_id = @root AND subject_id = @citingId AND decision_observation_id = @citingObservation
                    ORDER BY claim_observation_id
                    """, new { root, citingId, citingObservation }));
                var canonical = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{citingId}/identity");
                Assert.Equal(root, canonical.GetProperty("canonicalId").GetGuid());
                var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{root}/verified-identity");
                var sourcePaths = new Dictionary<string, string>();
                foreach (var profile in new[] { canonical, legacy })
                {
                    Assert.Equal(supports.Append(citing).Select(i => i.Source).Order(),
                        profile.GetProperty("identities").EnumerateArray().Select(i => i.GetProperty("source").GetString()).Order());
                    var links = profile.GetProperty("links").EnumerateArray().Where(link =>
                        link.GetProperty("method").GetString() == "named_document_citation").ToArray();
                    Assert.Equal(expectedIds, links.Select(link => link.GetProperty("canonicalEvidenceId").GetInt64()).Order());
                    foreach (var link in links)
                    {
                        Assert.Equal(root, link.GetProperty("canonicalId").GetGuid());
                        Assert.Equal(citingId, link.GetProperty("aliasId").GetGuid());
                        Assert.Equal(citingObservation, link.GetProperty("aliasEvidenceId").GetInt64());
                        Assert.Equal(Earlier.Key, link.GetProperty("referenceId").GetString());
                        var input = Assert.Single(supports, input => observations[input.Source].Observation ==
                            link.GetProperty("canonicalEvidenceId").GetInt64());
                        var pieces = link.GetProperty("sources").EnumerateArray().ToArray();
                        Assert.Equal(2, pieces.Length);
                        foreach (var publication in new[] { input, citing })
                        {
                            var piece = Assert.Single(pieces, p => p.GetProperty("dataset").GetString() == publication.Source);
                            Assert.Equal("page 1", piece.GetProperty("locator").GetString());
                            Assert.Equal(publication.Document.Sha256, piece.GetProperty("sha256").GetString());
                            Assert.Equal(publication.Document.Url, piece.GetProperty("url").GetString());
                            var path = "/api/canonical/sources/" + piece.GetProperty("id").GetString();
                            var document = await client.GetFromJsonAsync<JsonElement>(path);
                            Assert.Equal(publication.Document.Sha256, document.GetProperty("sha256").GetString());
                            Assert.Equal(publication.Document.Url, document.GetProperty("url").GetString());
                            sourcePaths[publication.Source] = path;
                        }
                    }
                }
                return sourcePaths;
            }
        });

    private static Task CheckPairAsync(bool citingFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = Publication("registre", 'a', new NamedAct(Earlier, "subject", []));
            var later = Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier]), registration: new PersonRegistration("annuaire", "88", IsPrimary: false));

            await Publish(citingFirst ? later : earlier);
            Assert.Empty(await History());
            await Publish(citingFirst ? earlier : later);
            Assert.Equal(["confirmed"], await History());

            var (root, alias, reference) = await db.QuerySingleAsync<(Guid, Guid, string)>("""
                SELECT c.claimant_id, c.subject_id, c.reference_id
                FROM knowledge.identity_candidate c
                JOIN knowledge.identity a ON a.id = c.claimant_id AND a.source = 'registre'
                JOIN knowledge.identity b ON b.id = c.subject_id AND b.source = 'rapport'
                WHERE c.method = 'named_document_citation' AND c.state = 'confirmed'
                """);
            Assert.Equal(Earlier.Key, reference);
            Assert.False(await projection.RebuildLegalUnitAsync("732829320", default));
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var proofPath = await CheckPublicProof();

            if (citingFirst)
            {
                await Publish(Publication("annuaire", 'c', null, registration: new PersonRegistration("annuaire", "88", IsPrimary: true)));
                Assert.Equal(["confirmed", "ambiguous"], await History());
                Assert.Equal(0, await Visible());
                var other = Publication("tiers", 'd', new NamedAct(Later with { Number = "8" }, "subject", [Earlier]));
                var person = Assert.IsType<PersonObservation>(Assert.Single(other.Observations));
                await Publish(other with { Observations = [person with { GivenName = "Dominique" }] });
                Assert.Equal(["confirmed", "ambiguous"], await History());
                await store.WithdrawAsync("annuaire", "observation", "person", default);
                Assert.Equal(["confirmed", "ambiguous", "confirmed"], await History());
                Assert.Equal(proofPath, await CheckPublicProof());
            }

            var withdrawn = citingFirst ? earlier : later;
            Assert.True(await projection.RebuildAsync(withdrawn.Source, default));
            Assert.Equal(proofPath, await CheckPublicProof());
            await store.WithdrawAsync(withdrawn.Source, "document", withdrawn.Document.ExternalId, default);
            Assert.Equal("superseded", (await History()).Last());
            Assert.Equal(0, await Visible());
            Assert.True(await projection.RebuildAsync(withdrawn.Source, default));
            Assert.Equal(0, await Visible());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(proofPath)).StatusCode);

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }

            Task<int> Visible() => db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'");

            async Task<string[]> History() => (await db.QueryAsync<string>("""
                SELECT current_state FROM knowledge.identity_resolution_transition
                WHERE method = 'named_document_citation' ORDER BY id
                """)).ToArray();

            async Task<string> CheckPublicProof()
            {
                var canonical = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{alias}/identity");
                Assert.Equal(root, canonical.GetProperty("canonicalId").GetGuid());
                var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{root}/verified-identity");
                string? path = null;
                foreach (var profile in new[] { canonical, legacy })
                {
                    Assert.Equal(["rapport", "registre"],
                        profile.GetProperty("identities").EnumerateArray().Select(i => i.GetProperty("source").GetString()).Order());
                    var link = Assert.Single(profile.GetProperty("links").EnumerateArray());
                    Assert.Equal("named_document_citation", link.GetProperty("method").GetString());
                    Assert.Equal(reference, link.GetProperty("referenceId").GetString());
                    var pieces = link.GetProperty("sources").EnumerateArray().ToArray();
                    Assert.Equal(2, pieces.Length);
                    var piece = Assert.Single(pieces, p => p.GetProperty("dataset").GetString() == (citingFirst ? "registre" : "rapport"));
                    Assert.Equal("page 1", piece.GetProperty("locator").GetString());
                    path = "/api/canonical/sources/" + piece.GetProperty("id").GetString();
                    var document = await client.GetFromJsonAsync<JsonElement>(path);
                    Assert.Equal(piece.GetProperty("sha256").GetString(), document.GetProperty("sha256").GetString());
                    Assert.Equal(piece.GetProperty("url").GetString(), document.GetProperty("url").GetString());
                }
                return path!;
            }
        });

    internal static ObservationSnapshot Publication(string source, char digest, NamedAct? act, PersonRegistration? registration = null)
    {
        var day = act?.Act.IssuedOn ?? Later.IssuedOn;
        var document = new ObservationDocument(source, "1", source, "Acte de qualification",
            $"https://example.test/{source}", "Test", DateTimeOffset.UtcNow, day, new string(digest, 64));
        var evidence = new ObservationEvidence("person", "page 1", "official_record", day,
            act?.Citations.Select(r => r.Key).ToArray() ?? [], SourceRecordId: "88");
        var person = new PersonObservation(evidence, registration is not null ? "annuaire:person:88" : source + "-titulaire",
            "Camille", "Exemple", OfficialId: registration, NamedAct: act);
        return new(source, document, [person], 1, 0, new Dictionary<string, int>());
    }
}
