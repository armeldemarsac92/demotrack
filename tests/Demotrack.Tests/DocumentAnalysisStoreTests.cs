using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Npgsql;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Demotrack.Tests;

public sealed class DocumentAnalysisStoreTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";
    private const string Kind = HatvpMobilityOpinionObservations.Source;
    private const string Response = "{\"id\":\"resp_test\",\"status\":\"completed\"}";
    private const string IncompleteResponse = "{\"id\":\"resp_test\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}";
    private const string Unknown = "openai-outcome-unknown";

    [PostgreSqlFact]
    public async Task BudgetConcurrentEtRepriseSurLaReponsePersistée()
    {
        var token = CancellationToken.None;
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_test_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var store = new DocumentAnalysisStore(dataSource);
            var queue = new EnrichmentQueue(dataSource);
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.source (key, revision) VALUES ('ethics', 1), (@Kind, 0)
                ON CONFLICT (key) DO UPDATE SET revision = EXCLUDED.revision;
                WITH document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                        collected_at, sha256)
                    VALUES ('ethics', 'catalogue', '1', 'test', 'catalogue', 'https://example.test', 'test',
                        statement_timestamp(), repeat('a', 64))
                    RETURNING id
                )
                INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
                SELECT gen_random_uuid(), 'ethics', 1, id, 1, 4, 0 FROM document;
                INSERT INTO knowledge.source_projection (source, revision) VALUES ('ethics', 1);
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day, settled_usd)
                VALUES ((clock_timestamp() AT TIME ZONE 'Europe/Paris')::date, 9.40);
                """, new { Kind });

            var jobs = new[] { await AddJobAsync(connection, "first"), await AddJobAsync(connection, "second") };
            var starts = await Task.WhenAll(jobs.Select(job => StartAsync(store, job.Claim, job.Input, token)));
            var accepted = Assert.Single(starts, start => start.Kind == DocumentAnalysisStartKind.Submit);
            Assert.Single(starts, start => start.Kind == DocumentAnalysisStartKind.BudgetDeferred);
            var winner = jobs[Array.IndexOf(starts, accepted)];
            var deferred = jobs[1 - Array.IndexOf(starts, accepted)];
            var attempt = Assert.IsType<DocumentAnalysisAttempt>(accepted.Attempt);
            Assert.Equal(0.40m, await connection.QuerySingleAsync<decimal>(
                "SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));
            Assert.True(await connection.QuerySingleAsync<bool>("""
                SELECT attempts = 0 AND lease_token IS NULL AND outcome = 'openai-daily-budget'
                   AND next_attempt_at = (((statement_timestamp() AT TIME ZONE 'Europe/Paris')::date + 1)::timestamp
                       AT TIME ZONE 'Europe/Paris')
                FROM knowledge.enrichment_request WHERE request_key = @RequestKey
                """, new { deferred.Claim.RequestKey }));

            // A successor cannot send after a process died while the remote outcome was unknown.
            await ExpireLeaseAsync(connection, winner.Claim);
            Assert.Null(await queue.ClaimAsync(Kind, Kind, token));
            var restarted = new DocumentAnalysisStore(dataSource);
            Assert.Equal(0.40m, await connection.QuerySingleAsync<decimal>(
                "SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));

            await restarted.RecordResponseAsync(attempt.Id, winner.Claim, winner.Input, Response, "resp_test", "{}", null, token);
            var recovery = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token)) with
                { Execution = EnrichmentExecution.Worker };
            Assert.Equal(winner.Claim.RequestKey, recovery.RequestKey);
            var resumed = await StartAsync(store, recovery, winner.Input with { MaySubmit = false }, token);
            Assert.Equal(DocumentAnalysisStartKind.Reuse, resumed.Kind);
            Assert.Equal(attempt.Id, resumed.Attempt?.Id);
            Assert.Equal(TestRequestJson(winner.Claim), resumed.Attempt?.RequestJson);
            Assert.Equal(Response, resumed.Attempt?.ResponseJson);
            await restarted.RecordResponseAsync(attempt.Id, winner.Claim, winner.Input, Response, "resp_test", "{}", 0.10m, token);
            await restarted.RecordResponseAsync(attempt.Id, winner.Claim, winner.Input, Response, "resp_test", "{}", 0.10m, token);
            Assert.Equal(9.50m, await connection.QuerySingleAsync<decimal>(
                "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget"));
            await VerifyHistoricalAdmissionAsync(dataSource, connection, store, recovery, winner.Input, attempt.Id, token);

            var retryClaim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
            Assert.Equal(deferred.Claim.RequestKey, retryClaim.RequestKey);
            var retry = await StartAsync(restarted, retryClaim, deferred.Input, token);
            Assert.Equal(DocumentAnalysisStartKind.Submit, retry.Kind);

            var copy = await AddJobAsync(connection, "copy");
            var compatible = winner.Input with { CatalogueObservationId = copy.Input.CatalogueObservationId,
                ReferenceUrl = copy.Input.ReferenceUrl, MaySubmit = false };
            Assert.Equal(attempt.Id, (await StartAsync(store, copy.Claim, compatible, token)).Attempt?.Id);
            Assert.Equal(2, await connection.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_binding WHERE attempt_id = @Id
                """, new { attempt.Id }));
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @ReferenceUrl)
                """, new { Kind, copy.Input.ReferenceUrl });
            Assert.Equal(DocumentAnalysisStartKind.Withdrawn, (await StartAsync(store, copy.Claim, compatible, token)).Kind);
            Assert.Equal(Response, (await StartAsync(store, recovery, winner.Input, token)).Attempt?.ResponseJson);
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @ReferenceUrl)
                """, new { Kind, winner.Input.ReferenceUrl });
            Assert.Equal(DocumentAnalysisStartKind.Withdrawn, (await StartAsync(store, recovery, winner.Input, token)).Kind);
            Assert.True(await connection.QuerySingleAsync<bool>("""
                SELECT binding.withdrawn_at IS NOT NULL AND binding.admitted_at IS NOT NULL
                    AND attempt.request_json IS NULL AND attempt.response_json IS NULL
                FROM knowledge.document_analysis_binding AS binding
                JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                WHERE attempt.id = @Id AND binding.admitted_batch_id IS NOT NULL
                """, new { attempt.Id }));

            var withdrawnAttempt = Assert.IsType<DocumentAnalysisAttempt>(retry.Attempt);
            await store.MarkUnknownAsync(withdrawnAttempt.Id, token);
            Assert.True(await queue.FinishAsync(retryClaim, Unknown, token, continuation: withdrawnAttempt.Id.ToString()));
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id)
                VALUES (@Kind, 'observation', @Kind || ':' || @RequestKey || ':subject')
                """, new { Kind, retryClaim.RequestKey });
            Assert.False(await store.RecordResponseAsync(withdrawnAttempt.Id, retryClaim, deferred.Input,
                Response, "resp_test", "{}", 0.20m, token));
            Assert.True(await connection.QuerySingleAsync<bool>("""
                SELECT request_json IS NULL AND response_json IS NULL AND settled_cost_usd = 0.20
                FROM knowledge.document_analysis_attempt WHERE id = @Id
                """, new { withdrawnAttempt.Id }));
            Assert.Null(await queue.ClaimAsync(Kind, Kind, token));

            var refused = await AddJobAsync(connection, "refused");
            var badBody = await StartAsync(store, refused.Claim, refused.Input, token, maximumCostUsd: 0.20m);
            Assert.Equal(DocumentAnalysisStartKind.Submit, badBody.Kind);
            await store.RecordFailureAsync(badBody.Attempt!.Id, "openai-request-refused", false, token);
            Assert.Equal(badBody.Attempt.Id, (await StartAsync(store, refused.Claim, refused.Input, token, maximumCostUsd: 0.20m)).Attempt?.Id);
            var changed = TestRequestJson(refused.Claim) + " ";
            var corrected = await StartAsync(store, refused.Claim, refused.Input, token, maximumCostUsd: 0.20m, json: changed);
            Assert.Equal(DocumentAnalysisStartKind.Submit, corrected.Kind);
            Assert.NotEqual(badBody.Attempt.Id, corrected.Attempt?.Id);

            // The seeded spend exercises the cap above. The remaining scenarios exercise the provider path.
            await connection.ExecuteAsync("UPDATE knowledge.document_analysis_daily_budget SET settled_usd = settled_usd - 9.40");
            await VerifyLeaseRecoveryAsync(connection, store, queue, winner.Input.ReuseKey, token);
            await VerifyActiveLeaseWithdrawalAsync(dataSource, connection, store, queue, token);
            await VerifyPublicationAsync(dataSource, connection, store, token);
            await VerifyRestrictedProposalAsync(dataSource, connection, store, queue, token);
            await VerifyUnreadableDocumentAsync(dataSource, connection, store, token);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database}");
        }
    }

    private static async Task VerifyLeaseRecoveryAsync(NpgsqlConnection connection, DocumentAnalysisStore store,
        EnrichmentQueue queue, string otherResponseKey, CancellationToken token)
    {
        var saved = await AddJobAsync(connection, "response-before-last-lease", attempts: 5);
        var submitted = await StartAsync(store, saved.Claim, saved.Input, token, maximumCostUsd: 0.01m);
        Assert.Equal(DocumentAnalysisStartKind.Submit, submitted.Kind);
        var submittedAttempt = Assert.IsType<DocumentAnalysisAttempt>(submitted.Attempt);
        await store.RecordResponseAsync(submittedAttempt.Id, saved.Claim, saved.Input,
            IncompleteResponse, "resp_test", "{}", 0.01m, token);
        // The worker that opened this lease may have predated the continuation write.
        await connection.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET continuation = NULL
            WHERE kind = @Kind AND request_key = @RequestKey
            """, saved.Claim);
        await ExpireLeaseAsync(connection, saved.Claim);
        var resumed = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
        Assert.Equal(saved.Claim.RequestKey, resumed.RequestKey);
        Assert.True(resumed.ResumeResponse);
        Assert.Equal(submittedAttempt.Id.ToString(), resumed.Continuation);
        await ExpireLeaseAsync(connection, resumed);

        var retried = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
        Assert.True(retried.ResumeResponse);
        Assert.Equal(resumed.Continuation, retried.Continuation);
        var budget = await connection.QuerySingleAsync<decimal>(
            "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget");
        Assert.Equal(DocumentAnalysisStartKind.RecoveryInputChanged, (await StartAsync(store, retried,
            saved.Input with { DocumentSha256 = Fingerprint("changed-pdf") }, token)).Kind);
        Assert.Equal(DocumentAnalysisStartKind.RecoveryInputChanged, (await StartAsync(store, retried,
            saved.Input with { ReuseKey = otherResponseKey }, token)).Kind);
        Assert.Equal(budget, await connection.QuerySingleAsync<decimal>(
            "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget"));
        var reused = await StartAsync(store, retried, saved.Input with
        {
            ReuseKey = Fingerprint("excerpt-experimental-contract"), RecoveryReuseKeys = [saved.Input.ReuseKey],
            MaySubmit = false
        }, token);
        Assert.Equal(DocumentAnalysisStartKind.Reuse, reused.Kind);
        Assert.Equal(submittedAttempt.Id, reused.Attempt?.Id);
        Assert.Equal(IncompleteResponse, reused.Attempt?.ResponseJson);
        Assert.Equal(budget, await connection.QuerySingleAsync<decimal>(
            "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget"));
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT validation_outcome IS NULL AND validated_at IS NULL AND validation_reason IS NULL
            FROM knowledge.document_analysis_attempt WHERE id = @Id
            """, new { submittedAttempt.Id }));

        await connection.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET documentary_generation = documentary_generation + 1, attempts = 0
            WHERE kind = @Kind AND request_key = @RequestKey
            """, new { retried.Kind, retried.RequestKey });
        Assert.Equal(DocumentAnalysisStartKind.Superseded, (await StartAsync(store, retried, saved.Input, token)).Kind);
        Assert.False(await queue.FinishAsync(retried, "documented", token));
        var regenerated = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
        Assert.Equal(retried.DocumentaryGeneration + 1, regenerated.DocumentaryGeneration);
        Assert.False(regenerated.ResumeResponse);
        Assert.Null(regenerated.Continuation);
        Assert.True(await queue.FinishAsync(regenerated, "documented", token));

        var timedOut = await AddJobAsync(connection, "last-lease-timeout", attempts: 6);
        var timedOutStart = await StartAsync(store, timedOut.Claim, timedOut.Input, token, maximumCostUsd: 0.01m);
        Assert.Equal(DocumentAnalysisStartKind.Submit, timedOutStart.Kind);
        var timedOutAttempt = Assert.IsType<DocumentAnalysisAttempt>(timedOutStart.Attempt);
        await store.RecordResponseAsync(timedOutAttempt.Id, timedOut.Claim, timedOut.Input, Response, "resp_test", "{}", 0.01m, token);
        Assert.True(await queue.FinishAsync(timedOut.Claim, "timeout", token, retryable: true));
        for (var localAttempt = 1; localAttempt <= 2; localAttempt++)
        {
            Assert.Null(await queue.ClaimAsync(Kind, Kind, token));
            await connection.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = @Kind AND request_key = @RequestKey AND next_attempt_at IS NOT NULL
                """, timedOut.Claim);
            var replay = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
            Assert.True(replay.ResumeResponse);
            Assert.Equal(localAttempt, replay.Attempts);
            Assert.Equal(timedOutAttempt.Id.ToString(), replay.Continuation);
            Assert.True(localAttempt == 1
                ? await queue.FinishAsync(replay, "timeout", token, retryable: true)
                : await queue.FinishAsync(replay, MobilityReadingPilotRun.CapturedOutcome, token));
        }
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT outcome = @CapturedOutcome AND next_attempt_at IS NULL AND continuation IS NULL
            FROM knowledge.enrichment_request WHERE (kind, request_key) = (@Kind, @RequestKey)
            """, new { MobilityReadingPilotRun.CapturedOutcome, timedOut.Claim.Kind, timedOut.Claim.RequestKey }));

        var late = await AddJobAsync(connection, "last-lease-late", attempts: 6);
        var uncertain = await StartAsync(store, late.Claim, late.Input, token, maximumCostUsd: 0.01m);
        Assert.Equal(DocumentAnalysisStartKind.Submit, uncertain.Kind);
        var uncertainAttempt = Assert.IsType<DocumentAnalysisAttempt>(uncertain.Attempt);
        await ExpireLeaseAsync(connection, late.Claim);
        Assert.Null(await queue.ClaimAsync(Kind, Kind, token));
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT outcome = @Unknown AND continuation = @Id::text AND next_attempt_at IS NULL AND lease_token IS NULL
            FROM knowledge.enrichment_request WHERE kind = @Kind AND request_key = @RequestKey
            """, new { Unknown, uncertainAttempt.Id, late.Claim.Kind, late.Claim.RequestKey }));
        await store.RecordResponseAsync(uncertainAttempt.Id, late.Claim, late.Input, Response, "resp_test", "{}", 0.01m, token);
        var receivedLate = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token));
        Assert.True(receivedLate.ResumeResponse);
        Assert.Equal(uncertainAttempt.Id, (await StartAsync(store, receivedLate, late.Input, token)).Attempt?.Id);
        Assert.True(await queue.FinishAsync(receivedLate, MobilityReadingPilotRun.CapturedOutcome, token));

        var refused = await AddJobAsync(connection, "last-lease-refused", attempts: 6);
        var failed = await StartAsync(store, refused.Claim, refused.Input, token, maximumCostUsd: 0.01m);
        Assert.Equal(DocumentAnalysisStartKind.Submit, failed.Kind);
        await ExpireLeaseAsync(connection, refused.Claim);
        Assert.Null(await queue.ClaimAsync(Kind, Kind, token));
        await store.RecordFailureAsync(failed.Attempt!.Id, "openai-request-refused", false, token);
        Assert.Null(await queue.ClaimAsync(Kind, Kind, token));
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT outcome = 'openai-request-refused' AND continuation IS NULL AND next_attempt_at IS NULL
            FROM knowledge.enrichment_request WHERE kind = @Kind AND request_key = @RequestKey
            """, new { refused.Claim.Kind, refused.Claim.RequestKey }));
    }

    private static async Task VerifyActiveLeaseWithdrawalAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection,
        DocumentAnalysisStore store, EnrichmentQueue queue, CancellationToken token)
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/03/opinion-test.pdf";
        var (claim, input) = await AddJobAsync(connection, "active-lease-withdrawal", referenceUrl: url);
        var alias = await AddJobAsync(connection, "active-response-alias");
        var (opinion, bytes) = PilotDocument(claim, input);
        const string lateResponse = """
            {"id":"resp_late_test","status":"incomplete","usage":{"input_tokens":100,"input_tokens_details":{"cached_tokens":0},"output_tokens":20}}
            """;
        using var transport = new ResponsesTransport(bytes, async () =>
        {
            var reuseKey = await connection.QuerySingleAsync<string>("""
                SELECT reuse_key FROM knowledge.document_analysis_attempt WHERE origin_lease_token = @LeaseToken
                """, claim);
            var shared = await StartAsync(store, alias.Claim, alias.Input with { ReuseKey = reuseKey, MaySubmit = false }, token);
            Assert.Equal(DocumentAnalysisStartKind.InProgress, shared.Kind);
            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @url)
                """, new { Kind, url });
            return lateResponse;
        });
        var run = PilotRun(dataSource, store, transport, claim.RequestKey, bytes, apiKey: "test-only");

        var result = await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token);
        Assert.Equal(new EnrichmentResult("withdrawn"), result);
        Assert.True(await queue.FinishAsync(claim, result.Outcome, token));
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT attempt.response_json = @lateResponse AND attempt.settled_cost_usd = 0.0004
                AND request.outcome = 'withdrawn' AND request.next_attempt_at IS NULL
            FROM knowledge.document_analysis_attempt AS attempt
            JOIN knowledge.enrichment_request AS request ON (request.kind, request.request_key) = (@Kind, @RequestKey)
            WHERE attempt.origin_lease_token = @LeaseToken
            """, new { lateResponse, claim.Kind, claim.RequestKey, claim.LeaseToken }));
    }

    private static async Task VerifyRestrictedProposalAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection,
        DocumentAnalysisStore store, EnrichmentQueue queue, CancellationToken token)
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/03/opinion-proposal.pdf";
        var (reserved, input) = await AddJobAsync(connection, "restricted-proposal", referenceUrl: url);
        var claim = reserved with { Execution = EnrichmentExecution.Worker };
        var (opinion, bytes) = PilotDocument(claim, input);
        var documentKey = $"{Kind}:{claim.RequestKey}";
        var legacySource = new ObservationDocument(documentKey, "rules:42", "HATVP", "Avis de mobilité", url,
            "test", DateTimeOffset.UtcNow, null, input.DocumentSha256);
        var legacyPerson = new PersonObservation(new ObservationEvidence(documentKey + ":subject", "1",
            "official_record", input.OpinionOn, [url]), documentKey + ":subject", "Camille", "Exemple");
        var legacy = await new SnapshotStore(dataSource).AcceptEvidenceAsync(
            new ObservationSnapshot(Kind, legacySource, [legacyPerson], 1, 0, new Dictionary<string, int>(),
                PublicationScope: claim.RequestKey), claim, input.CatalogueObservationId!.Value, input.OpinionOn, token);
        Assert.Equal("accepted", legacy.Outcome);

        const string proposalText = """
            {"issue":"findings","coverage":{"pages":[1],"reason":null},"observations":[
              {"type":"person","id":"p","given_name":"Camille","family_name":"Exemple",
               "citations":[{"page":1,"quote":"Camille Exemple","start_utf8_offset":null}],"uncertainty":null},
              {"type":"organization","id":"o","name":"Organisation Exemple","original_type":null,"citations":[],"uncertainty":null},
              {"type":"position","id":"r","person_ref":"p","organization_ref":"o","holder_mention":"Camille Exemple",
               "attribution":"named","title":"Conseillère","normalized_title":null,"position_kind":"administrative_assignment",
               "state":"exercised","exercise_period":"ended","starts_on":{"raw":"en mars 2024","value":"2024-03-01",
               "precision":"month"},"ends_on":null,"citations":[],"uncertainty":null}
            ]}
            """;
        var completed = JsonSerializer.Serialize(new
        {
            id = "resp_proposal_test",
            status = "completed",
            output = new[] { new { type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = proposalText } } } },
            usage = new { input_tokens = 100, input_tokens_details = new { cached_tokens = 0 }, output_tokens = 20 }
        });
        using var transport = new ResponsesTransport(bytes, async () =>
        {
            await ExpireLeaseAsync(connection, claim);
            return completed;
        });
        var run = PilotRun(dataSource, store, transport, claim.RequestKey, bytes, apiKey: "test-only");
        Assert.Equal("superseded", (await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token)).Outcome);
        var attemptId = await connection.QuerySingleAsync<Guid>("""
            UPDATE knowledge.document_analysis_attempt
            SET validation_outcome = 'model_error', validated_at = TIMESTAMPTZ '2026-03-06 00:00:00+00'
            WHERE origin_lease_token = @LeaseToken AND response_json = @completed AND settled_cost_usd = 0.0004
            RETURNING id
            """, new { claim.LeaseToken, completed });
        var budget = await connection.QuerySingleAsync<decimal>(
            "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget");
        var scope = MobilityDocumentReading.ProposalScope(claim.RequestKey, attemptId);
        Assert.Equal(0, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM ingestion.batch WHERE source = @Kind AND publication_scope = @scope", new { Kind, scope }));

        await connection.ExecuteAsync("""
            SELECT ingestion.register_observed_position_types(ARRAY(
                SELECT 'catalogue_growth_fixture_type_' || item FROM generate_series(1, 2000) AS item
            ))
            """);
        var fresh = await AddJobAsync(connection, "new-request-with-large-catalogue", referenceUrl:
            "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/03/opinion-large-catalogue.pdf");
        var (freshOpinion, _) = PilotDocument(fresh.Claim, fresh.Input);
        using var offline = new ResponsesTransport(bytes, () => throw new InvalidOperationException("Appel OpenAI inattendu."));
        run = PilotRun(dataSource, store, offline, fresh.Claim.RequestKey, bytes, apiKey: "test-only");
        Assert.Equal("input-too-large",
            (await run.ObserveAsync(freshOpinion, fresh.Claim, fresh.Input.CatalogueObservationId!.Value, token)).Outcome);

        var replay = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, Kind, token)) with
            { Execution = EnrichmentExecution.Worker };
        Assert.True(replay.ResumeResponse);
        Assert.Equal(attemptId.ToString(), replay.Continuation);
        run = PilotRun(dataSource, store, offline, claim.RequestKey, bytes, apiKey: null);
        Assert.Equal(MobilityReadingPilotRun.CapturedOutcome,
            (await run.ObserveAsync(opinion, replay, input.CatalogueObservationId!.Value, token)).Outcome);
        Assert.Equal(MobilityReadingPilotRun.CapturedOutcome,
            (await run.ObserveAsync(opinion, replay with { ResumeResponse = false }, input.CatalogueObservationId!.Value, token)).Outcome);
        var batchId = await connection.QuerySingleAsync<Guid>("""
            SELECT proposal_batch_id FROM knowledge.document_analysis_binding
            WHERE attempt_id = @attemptId AND catalogue_observation_id = @CatalogueObservationId
              AND request_key = @RequestKey AND admitted_batch_id IS NULL AND withdrawn_at IS NULL
            """, new { attemptId, input.CatalogueObservationId, claim.RequestKey });
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT position.temporal_status = 'ended' AND position.title = 'Conseillère'
               AND position.effective_from = DATE '2024-03-01' AND position.effective_from_precision = 'month'
               AND position.effective_from_raw = 'en mars 2024'
               AND person.given_name = 'Camille' AND organization.display_name = 'Organisation Exemple'
               AND (SELECT count(*) FROM ingestion.observation WHERE batch_id = @batchId AND visibility = 'restricted') = 3
               AND NOT EXISTS (SELECT FROM ingestion.public_observation WHERE batch_id = @batchId)
               AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = @batchId)
               AND NOT EXISTS (SELECT FROM ingestion.source_scope WHERE (source, scope) = (@Kind, @scope))
               AND (SELECT revision FROM ingestion.source_scope WHERE (source, scope) = (@Kind, @RequestKey)) = @Revision
               AND EXISTS (SELECT FROM ingestion.public_observation WHERE batch_id = @legacyBatchId)
               AND (SELECT count(*) FROM ingestion.batch WHERE source = @Kind AND publication_scope = @scope) = 1
            FROM ingestion.position_observation AS position
            JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
                (position.batch_id, position.person_key)
            JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id) =
                (position.batch_id, position.organization_key)
            WHERE position.batch_id = @batchId
            """, new { batchId, Kind, scope, claim.RequestKey, legacy.Revision, legacyBatchId = legacy.BatchId }));

        Assert.Equal(budget, await connection.QuerySingleAsync<decimal>(
            "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget"));

        var aliasOne = await AddJobAsync(connection, "proposal-withdrawal-alias-one");
        var aliasTwo = await AddJobAsync(connection, "proposal-withdrawal-alias-two");
        var reuseKey = await connection.QuerySingleAsync<string>("""
            SELECT reuse_key FROM knowledge.document_analysis_attempt WHERE id = @attemptId
            """, new { attemptId });
        foreach (var alias in new[] { aliasOne, aliasTwo })
            Assert.Equal(attemptId, (await StartAsync(store, alias.Claim, alias.Input with { ReuseKey = reuseKey }, token)).Attempt?.Id);

        var independent = replay with { ResumeResponse = false };
        var second = await StartAsync(store, independent, input, token, maximumCostUsd: 0.01m);
        Assert.Equal(DocumentAnalysisStartKind.Submit, second.Kind);
        var otherId = Assert.IsType<DocumentAnalysisAttempt>(second.Attempt).Id;
        await store.RecordResponseAsync(otherId, independent, input, completed, "resp_other_test", "{}", 0.01m, token);
        var otherProposal = Assert.IsType<ObservationSnapshot>(MobilityDocumentReading.BuildProposal(
            new MobilityDocumentReadingDocument(opinion, input.DocumentSha256, ["Page 1"], DateTimeOffset.UtcNow),
            completed, otherId));
        var otherBatch = await new SnapshotStore(dataSource).AcceptAnalysisProposalAsync(
            otherProposal, independent, input, otherId, completed, token);
        Assert.Equal("accepted", otherBatch.Outcome);

        await connection.ExecuteAsync("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @Kind, 'observation', external_id FROM ingestion.observation WHERE batch_id = @batchId AND kind = 'position'
            """, new { Kind, batchId });
        Assert.Equal("withdrawn", (await run.ObserveAsync(opinion, replay, input.CatalogueObservationId!.Value, token)).Outcome);
        Assert.Equal(DocumentAnalysisStartKind.Reuse, (await StartAsync(store, independent, input, token)).Kind);
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT binding.withdrawn_at IS NOT NULL AND attempt.response_json = @completed
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            WHERE attempt.id = @attemptId AND binding.request_key = @RequestKey
            """, new { attemptId, claim.RequestKey, completed }));

        await connection.ExecuteAsync("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @proposalKey)
            """, new { Kind, proposalKey = otherProposal.Document.ExternalId });
        Assert.Equal(DocumentAnalysisStartKind.Withdrawn, (await StartAsync(store, independent, input, token)).Kind);
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT binding.withdrawn_at IS NOT NULL AND attempt.response_json IS NULL
                AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @BatchId)
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            WHERE attempt.id = @otherId AND binding.proposal_batch_id = @BatchId
            """, new { otherId, otherBatch.BatchId }));

        await connection.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET documentary_generation = documentary_generation + 1
            WHERE kind = @Kind AND request_key = @RequestKey
            """, claim);
        var regenerated = independent with { DocumentaryGeneration = independent.DocumentaryGeneration + 1 };
        Assert.Equal("withdrawn", (await run.ObserveAsync(opinion, regenerated, input.CatalogueObservationId!.Value, token)).Outcome);
        Assert.True(await queue.FinishAsync(regenerated, "withdrawn", token));

        // The second alias withdrawal must see the first one commit before deciding whether to redact the attempt.
        await using var otherConnection = await dataSource.OpenConnectionAsync(token);
        await using var firstWithdrawal = await connection.BeginTransactionAsync(token);
        const string withdrawAlias = """
            INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @ReferenceUrl)
            """;
        await connection.ExecuteAsync(new CommandDefinition(withdrawAlias,
            new { Kind, aliasOne.Input.ReferenceUrl }, firstWithdrawal, cancellationToken: token));
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var secondWithdrawal = otherConnection.ExecuteAsync(new CommandDefinition(withdrawAlias,
            new { Kind, aliasTwo.Input.ReferenceUrl }, cancellationToken: wait.Token));
        while (!secondWithdrawal.IsCompleted && !await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                   SELECT @blocker = ANY(pg_blocking_pids(@waiting))
                   """, new { blocker = connection.ProcessID, waiting = otherConnection.ProcessID },
                   firstWithdrawal, cancellationToken: wait.Token)))
            await Task.Delay(TimeSpan.FromMilliseconds(20), wait.Token);
        var serialized = !secondWithdrawal.IsCompleted;
        await firstWithdrawal.CommitAsync(token);
        await secondWithdrawal;
        Assert.True(serialized);

        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT binding.withdrawn_at IS NOT NULL AND binding.proposal_batch_id = @batchId
                AND attempt.response_json IS NULL AND attempt.request_json IS NULL
                AND attempt.settled_cost_usd = 0.0004 AND attempt.validation_outcome = 'model_error'
                AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @batchId)
                AND EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @legacyBatchId)
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            WHERE attempt.id = @attemptId AND binding.request_key = @RequestKey
            """, new { attemptId, batchId, claim.RequestKey, legacyBatchId = legacy.BatchId }));
    }

    private static async Task VerifyPublicationAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection,
        DocumentAnalysisStore store, CancellationToken token)
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/03/opinion-publication.pdf";
        const string page = "Camille Exemple a exerce comme directrice et envisage de devenir conseillere.";
        var (reserved, input) = await AddJobAsync(connection, "publication", referenceUrl: url);
        var claim = reserved with { Execution = EnrichmentExecution.Worker };
        var (opinion, bytes) = PilotDocument(claim, input, text: page);
        const string observations = """
            {"issue":"findings","coverage":{"pages":[1],"reason":null},"observations":[
              {"type":"person","id":"p","given_name":"Camille","family_name":"Exemple",
               "citations":[{"line_id":1}],"uncertainty":null},
              {"type":"position","id":"r","person_ref":"p","organization_ref":null,"holder_mention":"Camille Exemple",
               "attribution":"named","title":"directrice","normalized_title":null,
               "classification":{"code":"administrative_assignment"},"state":"exercised","exercise_period":"ended",
               "starts_on":null,"ends_on":null,"citations":[{"line_id":1,"supports":["holder","role","modality","classification"]}],
               "uncertainty":null},
              {"type":"position","id":"s","person_ref":"p","organization_ref":null,"holder_mention":"Camille Exemple",
               "attribution":"named","title":"conseillere","normalized_title":null,
               "classification":{"code":"administrative_assignment"},"state":"planned","exercise_period":null,
               "starts_on":null,"ends_on":null,"citations":[{"line_id":1,"supports":["holder","role","modality","classification"]}],
               "uncertainty":null}
            ]}
            """;
        var response = JsonSerializer.Serialize(new
        {
            id = "resp_publish_test",
            status = "completed",
            output = new[] { new { type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = observations } } } },
            usage = new { input_tokens = 100, input_tokens_details = new { cached_tokens = 0 }, output_tokens = 20 }
        });
        using var transport = new ResponsesTransport(bytes, () => Task.FromResult(response));
        var run = PilotRun(dataSource, store, transport, claim.RequestKey, bytes, "test-only", publicLength: page.Length);
        Assert.Equal("documented", (await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token)).Outcome);
        var batch = await connection.QuerySingleAsync<Guid>("""
            SELECT binding.admitted_batch_id FROM knowledge.document_analysis_binding AS binding
            JOIN ingestion.batch AS batch ON batch.id = binding.admitted_batch_id
            JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope, scope.revision) =
                (batch.source, batch.publication_scope, batch.revision)
            WHERE binding.request_key = @RequestKey
            """, claim);
        Assert.Equal("ended", await connection.QuerySingleAsync<string>("""
            SELECT position.temporal_status FROM ingestion.position_observation AS position
            JOIN ingestion.public_observation AS proof ON proof.id = position.observation_id
            WHERE position.batch_id = @batch
            """, new { batch }));
        Assert.Equal(2, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM ingestion.position_observation WHERE batch_id = @batch", new { batch }));

        using var noProvider = new ResponsesTransport(bytes,
            () => throw new InvalidOperationException("Appel OpenAI inattendu pendant le rejeu."));
        run = PilotRun(dataSource, store, noProvider, claim.RequestKey, bytes, null, publicLength: page.Length);
        Assert.Equal("documented", (await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token)).Outcome);
        Assert.Equal(1, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM events.event_journal WHERE import_id = @batch", new { batch }));

        var missing = HatvpMobilityOpinionObservations.BuildSnapshot(opinion,
            new(Fingerprint(url + ":unavailable"), DateTimeOffset.UtcNow));
        Assert.Equal("accepted", (await new SnapshotStore(dataSource).AcceptEvidenceAsync(missing,
            claim, input.CatalogueObservationId!.Value, input.OpinionOn, token)).Outcome);
        Assert.Equal(0, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM ingestion.public_observation WHERE batch_id = @batch", new { batch }));
        await connection.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET input_revision = input_revision + 1
            WHERE kind = @Kind AND request_key = @RequestKey
            """, claim);
        claim = claim with { InputRevision = claim.InputRevision + 1 };
        Assert.Equal("documented", (await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token)).Outcome);
        var returnedBatch = await connection.QuerySingleAsync<Guid>("""
            SELECT admitted_batch_id FROM knowledge.document_analysis_binding
            WHERE request_key = @RequestKey AND admitted_batch_id IS NOT NULL
            """, claim);
        Assert.NotEqual(batch, returnedBatch);
        Assert.Equal("documented", (await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token)).Outcome);

        var (downloaded, _) = await new HatvpMobilityOpinionConnector(noProvider, TimeProvider.System).ReadDocumentAsync(opinion, token);
        var pdf = Assert.IsType<MobilityDocumentReadingDocument>(downloaded);
        var approval = new MobilityTransferApproval("test", "Camille Exemple", [new(1, 0, page.Length)]);
        var transfer = MobilityDocumentReading.BuildInput(pdf,
            [new(1, 0, Encoding.UTF8.GetByteCount(Assert.Single(pdf.Pages)))], approval.PublicPassages);
        const string previousContract = "hatvp-mobility-observations-v4-excerpt-p10-fields-sol";
        var previousReuseKey = MobilityReadingPilotRun.ReuseKey(previousContract, approval,
            Assert.IsType<string>(transfer), "proj_test", "Global");
        var previousAttempt = await connection.QuerySingleAsync<Guid>("""
            UPDATE knowledge.document_analysis_attempt AS attempt
            SET contract_version = @previousContract, prompt_version = '10', reuse_key = @previousReuseKey
            FROM knowledge.document_analysis_binding AS binding
            WHERE binding.attempt_id = attempt.id AND binding.admitted_batch_id = @returnedBatch
            RETURNING attempt.id
            """, new { returnedBatch, previousContract, previousReuseKey });
        var recovery = claim with { ResumeResponse = true, Continuation = previousAttempt.ToString() };
        Assert.Equal("documented", (await run.ObserveAsync(opinion, recovery, input.CatalogueObservationId!.Value, token)).Outcome);
        Assert.Equal(1, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM events.event_journal WHERE import_id = @returnedBatch", new { returnedBatch }));
        await connection.ExecuteAsync("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @url)
            """, new { Kind, url });
        Assert.Equal(0, await connection.QuerySingleAsync<int>(
            "SELECT count(*) FROM ingestion.public_observation WHERE batch_id = @returnedBatch", new { returnedBatch }));
        Assert.Equal(0.0004m, await connection.QuerySingleAsync<decimal>("""
            SELECT settled_cost_usd FROM knowledge.document_analysis_attempt
            WHERE origin_lease_token = @LeaseToken AND request_json IS NULL AND response_json IS NULL
            """, claim));
    }

    private static async Task VerifyUnreadableDocumentAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection,
        DocumentAnalysisStore store, CancellationToken token)
    {
        var (claim, input) = await AddJobAsync(connection, "unreadable-document", referenceUrl:
            "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/03/opinion-unreadable.pdf");
        var (opinion, bytes) = PilotDocument(claim, input, readable: false);
        using var transport = new ResponsesTransport(bytes, () => throw new InvalidOperationException("Appel OpenAI inattendu."));
        var run = PilotRun(dataSource, store, transport, claim.RequestKey, bytes, apiKey: null, transferAuthorization: null);
        Assert.Equal(new EnrichmentResult("unreadable"), await run.ObserveAsync(opinion, claim, input.CatalogueObservationId!.Value, token));
        Assert.Equal(new EnrichmentResult(MobilityReadingPilotRun.RecoveryInputChanged),
            await run.ObserveAsync(opinion, claim with { ResumeResponse = true }, input.CatalogueObservationId!.Value, token));
    }

    private static (EthicsOpinionObservation, byte[]) PilotDocument(EnrichmentClaim claim, DocumentAnalysisInput input,
        bool readable = true, string text = "Avis de mobilite fictif")
    {
        var catalogue = new ObservationDocument(EthicsConnector.Source, "1", "HATVP", "Catalogue",
            EthicsConnector.CatalogueUrl, "test", DateTimeOffset.UnixEpoch, null, Fingerprint("catalogue"));
        var opinion = new EthicsOpinionObservation(new ObservationEvidence(claim.RequestKey, "1", "official_record",
            input.OpinionOn, [input.ReferenceUrl], Document: catalogue), claim.RequestKey, input.OpinionOn,
            "Reconversion professionnelle (agent)", null, input.ReferenceUrl);
        var pdf = new PdfDocumentBuilder();
        var page = pdf.AddPage(PageSize.A4);
        if (readable)
            page.AddText(text, 10, new PdfPoint(40, 750), pdf.AddStandard14Font(Standard14Font.Helvetica));
        return (opinion, pdf.Build());
    }

    private static MobilityReadingPilotRun PilotRun(NpgsqlDataSource dataSource, DocumentAnalysisStore store,
        ResponsesTransport transport, string requestKey, byte[] bytes, string? apiKey, string? transferAuthorization = "test",
        int publicLength = 20)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:MobilityReadingPilot:Database"] = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database,
            ["Canonical:MobilityReadingPilot:RequestKey"] = requestKey,
            ["Canonical:MobilityReadingPilot:ApprovedSha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            ["Canonical:MobilityReadingPilot:TransferAuthorization"] = transferAuthorization,
            ["Canonical:MobilityReadingPilot:HolderName"] = "Camille Exemple",
            ["Canonical:MobilityReadingPilot:PublicPassages:0:Page"] = "1",
            ["Canonical:MobilityReadingPilot:PublicPassages:0:StartUtf8Offset"] = "0",
            ["Canonical:MobilityReadingPilot:PublicPassages:0:EndUtf8Offset"] = publicLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Canonical:MobilityReadingPilot:ProjectId"] = "proj_test",
            ["Canonical:MobilityReadingPilot:Region"] = "Global",
            ["OPENAI_API_KEY"] = apiKey
        }).Build();
        var pilot = new MobilityReadingPilot(configuration, dataSource);
        var responses = new MobilityResponsesClient(transport, pilot, TimeProvider.System);
        return new MobilityReadingPilotRun(pilot, new HatvpMobilityOpinionConnector(transport, TimeProvider.System),
            responses, new DocumentResponsesRun(responses, store), new SnapshotStore(dataSource));
    }

    private static async Task VerifyHistoricalAdmissionAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection,
        DocumentAnalysisStore analyses, EnrichmentClaim claim, DocumentAnalysisInput input, Guid attemptId,
        CancellationToken token)
    {
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var snapshots = new SnapshotStore(dataSource);
        var documentKey = $"{Kind}:{claim.RequestKey}";
        var document = new ObservationDocument(documentKey, input.DocumentVersion, "test", "avis test", input.ReferenceUrl,
            "test", DateTimeOffset.UtcNow, null, input.DocumentSha256);
        var person = new PersonObservation(new ObservationEvidence(documentKey + ":subject", "Page 1", "official_record",
            input.OpinionOn, [input.ReferenceUrl]), documentKey + ":subject", "Camille", "Exemple");
        var edition = new ObservationSnapshot(Kind, document, [person], 1, 0, new Dictionary<string, int>(),
            PublicationScope: claim.RequestKey);
        var stored = await snapshots.AcceptEvidenceAsync(edition, claim, input.CatalogueObservationId!.Value, input.OpinionOn, token);
        Assert.Equal("accepted", stored.Outcome);

        await connection.ExecuteAsync("""
            UPDATE knowledge.document_analysis_attempt
            SET validation_outcome = 'observations', validation_reason = 'historical',
                validated_at = TIMESTAMPTZ '2026-03-06 00:00:00+00'
            WHERE id = @attemptId;
            UPDATE knowledge.document_analysis_binding
            SET admitted_batch_id = @BatchId, admitted_at = TIMESTAMPTZ '2026-03-06 00:00:00+00'
            WHERE attempt_id = @attemptId;
            """, new { attemptId, stored.BatchId });
        var reused = await StartAsync(analyses, claim, input with { MaySubmit = false }, token);
        Assert.Equal(DocumentAnalysisStartKind.Reuse, reused.Kind);
        Assert.Equal(attemptId, reused.Attempt?.Id);
        Assert.Equal(Response, reused.Attempt?.ResponseJson);
        Assert.True(await connection.QuerySingleAsync<bool>("""
            SELECT binding.admitted_batch_id = @BatchId AND binding.admitted_at = TIMESTAMPTZ '2026-03-06 00:00:00+00'
                AND binding.withdrawn_at IS NULL AND attempt.validation_outcome = 'observations'
                AND attempt.validation_reason = 'historical' AND attempt.validated_at = TIMESTAMPTZ '2026-03-06 00:00:00+00'
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            WHERE attempt.id = @attemptId
            """, new { attemptId, stored.BatchId }));
    }

    private static Task<DocumentAnalysisStart> StartAsync(DocumentAnalysisStore store, EnrichmentClaim claim,
        DocumentAnalysisInput input, CancellationToken token, decimal maximumCostUsd = 0.40m, string? json = null) =>
        store.BeginAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(
            new OpenAiRequest(json ?? TestRequestJson(claim), maximumCostUsd, "1")), token);

    private static string TestRequestJson(EnrichmentClaim claim) => $$"""{"input":"{{claim.RequestKey}}"}""";

    private static string Fingerprint(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Task ExpireLeaseAsync(NpgsqlConnection connection, EnrichmentClaim claim) => connection.ExecuteAsync("""
        UPDATE knowledge.enrichment_request SET lease_expires_at = statement_timestamp()
        WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
        """, claim);

    private static async Task<(EnrichmentClaim Claim, DocumentAnalysisInput Input)> AddJobAsync(
        NpgsqlConnection connection, string key, int attempts = 1, string? referenceUrl = null)
    {
        var lease = Guid.NewGuid();
        var url = referenceUrl ?? $"https://example.test/{key}.pdf";
        var observationId = await connection.QuerySingleAsync<long>("""
            WITH proof AS (
                INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                    assertion_kind, visibility, document_references)
                SELECT id, @key, @key, 'ethics_opinion', '1', 'official_record', 'public', ARRAY[@url]
                FROM ingestion.batch WHERE source = 'ethics' AND revision = 1
                RETURNING id, batch_id
            )
            INSERT INTO ingestion.ethics_opinion_observation (observation_id, batch_id, opinion_number, opinion_on,
                category, reference_url)
            SELECT id, batch_id, @key, DATE '2026-03-05', 'Reconversion professionnelle (agent)', @url FROM proof
            RETURNING observation_id
            """, new { key, url });
        await connection.ExecuteAsync("""
            INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, lease_token,
                lease_expires_at, attempts)
            VALUES (@Kind, @key, 1, 0, @lease, statement_timestamp() + interval '2 minutes', @attempts)
            """, new { Kind, key, lease, attempts });
        return (new(Kind, key, 1, attempts, lease, Kind, 0), new(Fingerprint(key), "model", "1", "1", "1",
            observationId, new DateOnly(2026, 3, 5), url, Fingerprint(url), "1"));
    }

    private sealed class ResponsesTransport(byte[] pdf, Func<Task<string>> response) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.Method == HttpMethod.Get
                ? new ByteArrayContent(pdf) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } }
                : new StringContent(await response(), Encoding.UTF8, "application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        }
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }
}
