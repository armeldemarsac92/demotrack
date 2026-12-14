using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ArchivedMobilityTests
{
    private const string Input = """
        {"producer":"HATVP","opinion_number":"2024-9999","opinion_on":"2024-01-15",
         "category":"Reconversion professionnelle (agent)","position_types":[{"code":"direction","label":"Direction"}],
         "excerpts":[{"page":1,"lines":[{"id":1,"start_utf8_offset":0,"text":"Camille Exemple."}]},
                     {"page":2,"lines":[{"id":2,"start_utf8_offset":0,"text":"Elle a exercé les fonctions de Directrice chez Alpha."}]},
                     {"page":2,"lines":[{"id":3,"start_utf8_offset":80,"text":"Elle envisage de devenir Comptable chez Bêta."}]}]}
        """;

    private const string Output = """
        {"issue":"findings","coverage":{"pages":[1,2],"reason":null},"observations":[
          {"type":"person","id":"p","citations":[{"line_id":1}],"uncertainty":null,
           "given_name":"Camille","family_name":"Exemple"},
          {"type":"organization","id":"a","citations":[{"line_id":2}],"uncertainty":null,"name":"Alpha","original_type":null},
          {"type":"organization","id":"b","citations":[{"line_id":3}],"uncertainty":null,"name":"Bêta","original_type":null},
          {"type":"position","id":"job","person_ref":"p","organization_ref":"a","holder_mention":"Elle",
           "attribution":"anaphoric","title":"Directrice","normalized_title":null,"classification":{"code":"direction"},
           "state":"exercised","exercise_period":"ended","starts_on":null,"ends_on":null,"uncertainty":null,
           "citations":[{"line_id":1,"supports":["holder"]},{"line_id":2,"supports":["holder","role","organization","modality","classification"]}]},
          {"type":"position","id":"plan","person_ref":"p","organization_ref":"b","holder_mention":"Elle",
           "attribution":"anaphoric","title":"Comptable","normalized_title":null,"classification":{"label":"Comptabilité"},
           "state":"planned","exercise_period":null,"starts_on":null,"ends_on":null,"uncertainty":null,
           "citations":[{"line_id":1,"supports":["holder"]},{"line_id":3,"supports":["holder","role","organization","modality","classification"]}]}]}
        """;

    private static MobilityApproval Approval(string sha) => new(sha,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Input))),
        "Camille Exemple", [1, 2], [new("Directrice", "Elle", "Alpha", "ended", [2], [2], [2])]);

    [Theory]
    [InlineData("Directrice", "Comptable")]
    [InlineData("Elle", "Une autre personne")]
    [InlineData("planned", "exercised")]
    [InlineData("ended", "current")]
    [InlineData("[1,2]", "[1]")]
    [InlineData("\"uncertainty\":null", "\"uncertainty\":\"Attribution incertaine\"")]
    [InlineData("\"role\",", "")]
    [InlineData("\"line_id\":2", "\"line_id\":4")]
    [InlineData("findings", "incomplete")]
    public void ContradictionOrIncompleteProofKeepsTheWholeReadingPrivate(string original, string replacement)
    {
        var changed = Output.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(Output, changed);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonElement.Parse(changed));
        var approval = Approval("fixture") with { PublicLines = [1, 2, 3] };
        Assert.Null(MobilityAdmission.Read(analysis, "fixture", approval));
    }

    [Fact]
    public void TheEmployerInAProjectCannotReplaceTheOneInTheExercisedRole()
    {
        var changed = Output.Replace("\"organization_ref\":\"a\"", "\"organization_ref\":\"b\"", StringComparison.Ordinal)
            .Replace("\"line_id\":2,\"supports\":[\"holder\",\"role\",\"organization\",\"modality\",\"classification\"]",
                "\"line_id\":2,\"supports\":[\"holder\",\"role\",\"modality\",\"classification\"]},{\"line_id\":3,\"supports\":[\"organization\"]",
                StringComparison.Ordinal);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonElement.Parse(changed));
        Assert.Null(MobilityAdmission.Read(analysis, "fixture", Approval("fixture") with { PublicLines = [1, 2, 3] }));
    }

    [Fact]
    public void AProposedLabelCannotLeakFromThePrivateProject()
    {
        var changed = Output.Replace("\"code\":\"direction\"", "\"label\":\"Comptable chez Bêta\"", StringComparison.Ordinal);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonElement.Parse(changed));
        var admitted = MobilityAdmission.Read(analysis, "fixture", Approval("fixture"));
        var job = Assert.Single(admitted!.OfType<PositionObservation>(), p => p.Evidence.IsPublic);
        Assert.Equal("documented_position", job.PositionKind);
    }

    [Fact]
    public void PublicPassagesAloneCannotEstablishExerciseOrAuthorizeAChangedInput()
    {
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonElement.Parse(Output));
        var approval = Approval("fixture");
        Assert.Null(MobilityAdmission.Read(analysis, "fixture", approval with { Exercises = [] }));
        Assert.Null(MobilityAdmission.Read(analysis, "fixture", approval with { PublicLines = [1] }));
        Assert.Null(MobilityAdmission.Read(analysis with
        {
            Input = JsonElement.Parse(Input.Replace("a exercé", "envisage d’exercer", StringComparison.Ordinal))
        }, "fixture", approval));
    }

    [PostgreSqlFact]
    public Task ArchivedOpinionRequiresCurrentLeaseAndCatalogueAndIsRedactedOnWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string kind = HatvpMobilityOpinionEnrichment.Kind;
            const string producer = "HATVP";
            const string category = "Reconversion professionnelle (agent)";
            const string number = "2024-9999";
            const string opinionOn = "2024-01-15";
            const string officialUrl = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification.pdf";
            const string legacyKey = "ethics:qualification:legacy";
            const string model = "qualification";
            var request = JsonSerializer.Serialize(new { model, input = Input });
            var response = JsonSerializer.Serialize(new
            {
                status = "completed",
                output = new[] { new
                {
                    type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = Output } }
                } }
            });
            var approvedSha256 = Convert.ToHexStringLower(SHA256.HashData("Avis PDF fictif"u8));
            var attemptId = Guid.NewGuid();
            var catalogueBatchId = Guid.NewGuid();
            var proposalBatchId = Guid.NewGuid();
            var requestKey = $"ethics:{number}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(officialUrl)))}";
            var proposalScope = $"{requestKey}:responses:{attemptId:N}";
            var documentVersion = $"responses:2:3:{opinionOn}";
            await db.ExecuteAsync("""
                INSERT INTO ingestion.source (key, revision) VALUES ('ethics', 1), (@kind, 0);
                WITH catalogue AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('ethics', 'ethics:catalogue', '1', @producer, 'Catalogue de qualification', @CatalogueUrl,
                            @TermsUrl, now(), repeat('a', 64)) RETURNING id
                )
                INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
                SELECT @catalogueBatchId, 'ethics', 1, id, 1, 1, 0 FROM catalogue;
                INSERT INTO knowledge.source_projection (source, revision) VALUES ('ethics', 1);
                WITH entry AS (
                    INSERT INTO ingestion.observation
                        (batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references)
                    VALUES (@catalogueBatchId, @requestKey, @requestKey, 'ethics_opinion', 'Ligne de qualification',
                            'official_record', 'public', CAST(@opinionOn AS date), ARRAY[@officialUrl]) RETURNING id
                )
                INSERT INTO ingestion.ethics_opinion_observation
                    (observation_id, batch_id, opinion_number, opinion_on, category, reference_url)
                SELECT id, @catalogueBatchId, @number, CAST(@opinionOn AS date), @category, @officialUrl FROM entry;
                INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                SELECT observation_id, 'observation', @legacyKey FROM ingestion.ethics_opinion_observation;

                INSERT INTO knowledge.document_analysis_daily_budget (budget_day) VALUES (current_date);
                INSERT INTO knowledge.document_analysis_attempt
                    (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                     request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                     budget_day, reserved_cost_usd, status, response_json)
                VALUES (@attemptId, repeat('b', 64), @model, 'hatvp-mobility-observations-v4-excerpt-p10-fields-sol',
                        '10', '9', 'test', encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request,
                        @kind, @requestKey, gen_random_uuid(), current_date, 0.01, 'response_received', @response);
                WITH proposal AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES (@kind, @kind || ':' || @proposalScope, @documentVersion || ':capture:1',
                            @producer, 'Avis de qualification', @officialUrl, @TermsUrl, now(), @approvedSha256) RETURNING id
                )
                INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected,
                                             publication_mode, edition_order, publication_scope)
                SELECT @proposalBatchId, @kind, 1, id, 3, 1, 0, 'snapshot', NULL, @proposalScope
                FROM proposal;
                INSERT INTO ingestion.observation
                    (batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, document_references)
                VALUES (@proposalBatchId, 'person:qualification', 'person:qualification', 'person',
                        'Citation fictive', 'assertion', 'restricted', ARRAY[@officialUrl]);
                INSERT INTO knowledge.document_analysis_binding
                    (attempt_id, catalogue_observation_id, kind, request_key, input_revision, documentary_generation,
                     document_sha256, document_version, proposal_batch_id)
                SELECT @attemptId, observation_id, @kind, @requestKey, 1, 1, @approvedSha256, @documentVersion, @proposalBatchId
                FROM ingestion.ethics_opinion_observation;
                INSERT INTO knowledge.enrichment_request
                    (kind, request_key, input_revision, priority, documentary_generation, continuation)
                VALUES (@kind, @requestKey, 1, 1, 1, CAST(@attemptId AS text));
                """, new
            {
                kind,
                producer,
                category,
                number,
                opinionOn,
                officialUrl,
                legacyKey,
                model,
                request,
                response,
                approvedSha256,
                attemptId,
                catalogueBatchId,
                proposalBatchId,
                requestKey,
                proposalScope,
                documentVersion,
                EthicsConnector.CatalogueUrl,
                EthicsConnector.TermsUrl
            });

            var token = CancellationToken.None;
            var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(kind, token));
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var archived = Assert.IsType<ArchivedDocumentAnalysis>(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(attemptId, archived.AttemptId);
            Assert.Equal("findings", archived.Result.GetProperty("issue").GetString());
            var approval = Approval(approvedSha256);
            var admitted = Assert.IsAssignableFrom<IReadOnlyList<Observation>>(await reader.ReadAdmissibleAsync(claim, approval, token));
            var job = Assert.Single(admitted.OfType<PositionObservation>(), p => p.Evidence.IsPublic);
            var plan = Assert.Single(admitted.OfType<PositionObservation>(), p => !p.Evidence.IsPublic);
            Assert.Equal("Directrice", job.Title);
            Assert.Equal("planned", plan.TemporalStatus);
            Assert.Equal(job.PersonKey, plan.PersonKey);
            Assert.Contains("page 2", job.Evidence.Locator);
            Assert.False(Assert.Single(admitted.OfType<OrganizationObservation>(), o => o.SourceEntityId == plan.OrganizationKey)
                .Evidence.IsPublic);
            Assert.Null(await reader.ReadAdmissibleAsync(claim, approval with { DocumentSha256 = new string('b', 64) }, token));
            Assert.Null(await reader.ReadArchivedAsync(claim with { LeaseToken = Guid.NewGuid() }, approvedSha256, token));
            Assert.Null(await reader.ReadArchivedAsync(claim with { DocumentaryGeneration = 2 }, approvedSha256, token));
            await db.ExecuteAsync("UPDATE ingestion.source SET revision = 2 WHERE key = 'ethics'");
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            await db.ExecuteAsync("UPDATE ingestion.source SET revision = 1 WHERE key = 'ethics'");

            const string erased = """
                SELECT attempt.request_json IS NULL AND attempt.response_json IS NULL AND attempt.payload_redacted_at IS NOT NULL
                    AND binding.withdrawn_at IS NOT NULL
                    AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @proposalBatchId)
                FROM knowledge.document_analysis_attempt AS attempt
                JOIN knowledge.document_analysis_binding AS binding ON binding.attempt_id = attempt.id
                WHERE attempt.id = @attemptId
                """;
            await using (var transaction = await db.BeginTransactionAsync())
            {
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@kind, 'observation', 'person:qualification')
                    """, new { kind }, transaction);
                Assert.True(await db.QuerySingleAsync<bool>(erased, new { attemptId, proposalBatchId }, transaction));
                await transaction.RollbackAsync();
            }

            await new SnapshotStore(dataSource).WithdrawAsync("ethics", "observation", legacyKey, token);
            Assert.Null(await reader.ReadAdmissibleAsync(claim, approval, token));
            Assert.True(await db.QuerySingleAsync<bool>(erased, new { attemptId, proposalBatchId }));
            Assert.False(await db.QuerySingleAsync<bool>("""
                SELECT EXISTS (SELECT FROM events.event_journal) OR EXISTS (SELECT FROM events.outbox)
                """));
        });
}
