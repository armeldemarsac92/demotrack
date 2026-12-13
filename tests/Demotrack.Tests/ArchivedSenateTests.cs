using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ArchivedSenateTests
{
    [PostgreSqlFact]
    public Task ArchivedAffiliationRequiresCurrentLeaseAndIsRedactedOnCoverWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string kind = SenateHearingAnalysisEnrichment.Kind;
            const string requestKey = "r24-999:hearings";
            const string url = "https://www.senat.fr/rap/r24-999/r24-9991.html";
            const string cover = "https://www.senat.fr/rap/r24-999/r24-999.html";
            const string title = "Annexe de qualification";
            const string producer = "Sénat";
            const string license = "Conditions de reproduction du Sénat (https://www.senat.fr/mentions-legales.html)";
            const string depositedOn = "2025-03-20";
            const string contract = "senate-hearing-affiliations-v3";
            const string model = "qualification";
            const string person = "Camille Exemple";
            const string organization = "Institut des Estuaires";
            const string role = "directrice de recherche";
            var input = JsonSerializer.Serialize(new
            {
                source = new { Title = title, Producer = producer, Url = url, License = license, DepositedOn = depositedOn },
                paragraphs = new[] { new { paragraph = 1, text = $"{person}, {role} ({organization})." } }
            });
            var request = JsonSerializer.Serialize(new { model, input });
            var output = JsonSerializer.Serialize(new
            {
                affiliations = new[] { new { person, organization, role, hearing_on = (string?)null, paragraphs = new int?[] { null, 1 } } }
            });
            var response = JsonSerializer.Serialize(new
            {
                status = "completed",
                output = new[] { new
                {
                    type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = output } }
                } }
            });
            var approvedSha256 = Convert.ToHexStringLower(SHA256.HashData("Annexe fictive"u8));
            var attemptId = Guid.NewGuid();
            var documentVersion = $"{contract}:{depositedOn}";
            await db.ExecuteAsync("""
                INSERT INTO ingestion.source (key) VALUES (@kind) ON CONFLICT DO NOTHING;
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day) VALUES (current_date);
                INSERT INTO knowledge.document_analysis_attempt
                    (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                     request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                     budget_day, reserved_cost_usd, status, response_json)
                VALUES (@attemptId, repeat('b', 64), @model, @contract, '4', '2', 'test',
                        encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request, @kind, @requestKey,
                        gen_random_uuid(), current_date, 0.01, 'response_received', @response);
                WITH document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                                                    collected_at, published_on, sha256)
                    VALUES (@kind, @requestKey, 'analysis-input:' || @documentVersion, @producer, @title, @url,
                            @license, now(), CAST(@depositedOn AS date), @approvedSha256)
                    RETURNING id
                ), binding AS (
                    INSERT INTO knowledge.document_analysis_binding
                        (attempt_id, kind, request_key, input_revision, documentary_generation,
                         document_sha256, document_version, input_document_id, document_aliases)
                    SELECT @attemptId, @kind, @requestKey, id, 1, @approvedSha256, @documentVersion, id, ARRAY[@url, @cover]
                    FROM document RETURNING attempt_id, input_revision, documentary_generation
                )
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, documentary_generation,
                                                           continuation, documentary_input, senate_analysis_capture)
                SELECT @kind, @requestKey, binding.input_revision, 1, binding.documentary_generation,
                       attempt.id::text, decode(attempt.reuse_key, 'hex'),
                       jsonb_build_object('Mode', 'catalogue', 'Selector', CAST(@cover AS text),
                                          'ArchiveSession', NULL, 'ExecutionOrigin', 'manual_import')
                FROM binding JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                """, new
            {
                kind,
                requestKey,
                url,
                cover,
                title,
                producer,
                license,
                depositedOn,
                contract,
                model,
                request,
                response,
                approvedSha256,
                attemptId,
                documentVersion
            });

            var token = CancellationToken.None;
            var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(kind, token));
            var reader = new SenateHearingAnalysisEnrichment(dataSource);
            var archived = Assert.IsType<ArchivedSenateAnalysis>(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(attemptId, archived.AttemptId);
            Assert.Equal("manual_import", archived.ExecutionOrigin);
            var affiliation = Assert.Single(archived.Affiliations);
            Assert.Equal(person, affiliation.Person);
            Assert.Equal(organization, affiliation.Organization);
            Assert.Equal(role, affiliation.Role);
            Assert.Null(affiliation.HearingOn);
            Assert.Equal(1, affiliation.RoleParagraph);
            Assert.Null(await reader.ReadArchivedAsync(claim with { LeaseToken = Guid.NewGuid() }, approvedSha256, token));

            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET senate_analysis_capture = senate_analysis_capture ||
                    jsonb_build_object('Mode', 'manual', 'Selector', CAST(@path AS text));
                UPDATE knowledge.document_analysis_binding SET document_aliases = ARRAY[@url];
                """, new { path = new Uri(url).AbsolutePath, url });
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            await db.ExecuteAsync("UPDATE knowledge.document_analysis_binding SET document_aliases = ARRAY[@url, @cover]",
                new { url, cover });
            Assert.NotNull(await reader.ReadArchivedAsync(claim, approvedSha256, token));

            await new SnapshotStore(dataSource).WithdrawAsync(kind, "document", cover, token);
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempt.request_json IS NULL AND attempt.response_json IS NULL
                    AND attempt.payload_redacted_at IS NOT NULL AND binding.withdrawn_at IS NOT NULL
                FROM knowledge.document_analysis_attempt AS attempt
                JOIN knowledge.document_analysis_binding AS binding ON binding.attempt_id = attempt.id
                WHERE attempt.id = @attemptId
                """, new { attemptId }));
            Assert.False(await db.QuerySingleAsync<bool>("""
                SELECT EXISTS (SELECT FROM events.event_journal) OR EXISTS (SELECT FROM events.outbox)
                """));
        });
}
