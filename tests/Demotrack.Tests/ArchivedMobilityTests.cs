using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ArchivedMobilityTests
{
    private const string Input = """
        {"producer":"HATVP","opinion_number":"2024-9999","opinion_on":"2024-01-15",
         "category":"Reconversion professionnelle (agent)","position_types":[{"code":"direction","label":"Direction"}],
         "excerpts":[{"page":1,"lines":[{"id":1,"start_utf8_offset":0,"text":"Camille Exemple."}]},
                     {"page":2,"lines":[{"id":2,"start_utf8_offset":0,"text":"Elle a eu le poste de Directrice chez Alpha."}]},
                     {"page":3,"lines":[{"id":3,"start_utf8_offset":0,"text":"Elle envisage de devenir Comptable chez Beta."}]}]}
        """;

    private const string Output = """
        {"issue":"findings","coverage":{"pages":[1,2,3],"reason":null},"observations":[
          {"type":"person","id":"p","citations":[{"line_id":1}],"uncertainty":null,
           "given_name":"Camille","family_name":"Exemple"},
          {"type":"organization","id":"a","citations":[{"line_id":2}],"uncertainty":null,"name":"Alpha","original_type":null},
          {"type":"organization","id":"b","citations":[{"line_id":3}],"uncertainty":null,"name":"Beta","original_type":null},
          {"type":"position","id":"job","person_ref":"p","organization_ref":"a","holder_mention":"Elle",
           "attribution":"anaphoric","title":"Directrice","normalized_title":null,"classification":{"code":"direction"},
           "state":"exercised","exercise_period":"ended","starts_on":null,"ends_on":null,"uncertainty":null,
           "citations":[{"line_id":1,"supports":["holder"]},{"line_id":2,"supports":["holder","role","organization","modality","classification"]}]},
          {"type":"position","id":"plan","person_ref":"p","organization_ref":"b","holder_mention":"Elle",
           "attribution":"anaphoric","title":"Comptable","normalized_title":null,"classification":{"label":"Comptabilité"},
           "state":"planned","exercise_period":null,"starts_on":null,"ends_on":null,"uncertainty":null,
           "citations":[{"line_id":1,"supports":["holder"]},{"line_id":3,"supports":["holder","role","organization","modality","classification"]}]}]}
        """;

    private static MobilityApproval Approval(string sha, string input = Input, string title = "Directrice") => new(sha,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))),
        "Camille Exemple", [1, 2], [new(title, "Elle", "Alpha", "ended", [2], [2], [2])]);

    [Theory]
    [InlineData("Directrice", "Comptable")]
    [InlineData("Elle", "Une autre personne")]
    [InlineData("ended", "current")]
    [InlineData("[1,2,3]", "[1]")]
    [InlineData("\"uncertainty\":null", "\"uncertainty\":\"Attribution incertaine\"")]
    [InlineData("\"role\",", "")]
    [InlineData("\"line_id\":2", "\"line_id\":4")]
    [InlineData("findings", "refused")]
    public void NoObservationIsAdmittedWithoutAVerifiedExercise(string original, string replacement)
    {
        var changed = Output.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(Output, changed);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonElement.Parse(changed));
        var approval = Approval("fixture") with { PublicLines = [1, 2, 3] };
        Assert.Null(MobilityAdmission.Read(analysis, "fixture", approval));
    }

    [Theory]
    [InlineData("plan", "state", "\"exercised\"")]
    [InlineData("plan", "uncertainty", "\"Attribution incertaine\"")]
    [InlineData("plan", "title", "17")]
    [InlineData("plan", "id", "\"b\"")]
    [InlineData("plan", "citations", """
        [{"line_id":1,"supports":["holder"]},
         {"line_id":3,"supports":["holder","role","organization","modality","classification"]},
         {"line_id":3,"supports":["role"]}]
        """)]
    [InlineData("b", "name", "\"Gamma\"")]
    [InlineData("b", "type", "\"person\"")]
    public void ADefectiveProjectLeavesTheVerifiedExerciseAndItsEvidence(string id, string field, string value)
    {
        var result = JsonNode.Parse(Output)!;
        var item = result["observations"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == id)!;
        item[field] = JsonNode.Parse(value);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonSerializer.SerializeToElement(result));
        var admitted = MobilityAdmission.Read(analysis, "fixture", Approval("fixture") with { PublicLines = [1, 2, 3] });

        var job = Assert.Single(admitted!.OfType<PositionObservation>());
        Assert.Equal("Directrice", job.Title);
        Assert.True(job.Evidence.IsPublic);
        Assert.Contains("page 2", job.Evidence.Locator);
        Assert.Equal("Alpha", Assert.Single(admitted!.OfType<OrganizationObservation>()).DisplayName);
    }

    [Fact]
    public void ARepeatedIdentifierCannotBeUsedEvenWhenOneObservationIsMalformed()
    {
        var result = JsonNode.Parse(Output)!;
        result["observations"]!.AsArray().Add(JsonNode.Parse("""{"type":"organization","id":"a","name":17}"""));
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(Input), JsonSerializer.SerializeToElement(result));

        Assert.Null(MobilityAdmission.Read(analysis, "fixture", Approval("fixture")));
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("uncovered")]
    [InlineData("duplicate")]
    public void AnExerciseWithIndependentProofSurvivesAProblemWithAnotherExercise(string problem)
    {
        var input = Input.Replace("envisage de devenir", "a été", StringComparison.Ordinal);
        var fullOutput = Output.Replace("\"state\":\"planned\",\"exercise_period\":null",
            "\"state\":\"exercised\",\"exercise_period\":\"ended\"", StringComparison.Ordinal);
        var approval = Approval("fixture", input);
        approval = approval with
        {
            PublicLines = [1, 2, 3],
            Exercises = [.. approval.Exercises, new("Comptable", "Elle", "Beta", "ended", [3], [3], [3])]
        };
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(input), JsonElement.Parse(fullOutput));
        Assert.Collection(MobilityAdmission.Read(analysis, "fixture", approval)!.OfType<PositionObservation>(),
            job => Assert.Equal("Directrice", job.Title),
            job => Assert.Equal("Comptable", job.Title));

        var partial = JsonNode.Parse(fullOutput)!;
        var observations = partial["observations"]!.AsArray();
        var other = observations.Single(item => item!["id"]!.GetValue<string>() == "plan")!;
        switch (problem)
        {
            case "omitted":
                observations.Remove(other);
                break;
            case "uncovered":
                partial["issue"] = "incomplete";
                partial["coverage"] = JsonNode.Parse("""{"pages":[1,2],"reason":"Page 3 non lue"}""");
                break;
            case "duplicate":
                var duplicate = other.DeepClone();
                duplicate["id"] = "other";
                observations.Add(duplicate);
                break;
        }

        var admitted = MobilityAdmission.Read(analysis with { Result = JsonSerializer.SerializeToElement(partial) }, "fixture", approval);
        var position = Assert.Single(admitted!.OfType<PositionObservation>());
        Assert.True(position.Evidence.IsPublic);
        Assert.Equal("Directrice", position.Title);
        Assert.DoesNotContain("page 3", position.Evidence.Locator);
        Assert.Equal("Alpha", Assert.Single(admitted!.OfType<OrganizationObservation>()).DisplayName);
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
        var changed = Output.Replace("\"code\":\"direction\"", "\"label\":\"Comptable chez Beta\"", StringComparison.Ordinal);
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
            Input = JsonElement.Parse(Input.Replace("a eu", "envisage d’avoir", StringComparison.Ordinal))
        }, "fixture", approval));
    }

    private const string Kind = HatvpMobilityOpinionEnrichment.Kind;
    private const string LegacyKey = "ethics:qualification:legacy";

    private static async Task<(string Key, Guid Attempt, Guid Proposal, byte[] Bytes, MobilityApproval Approval)>
        ArchiveAsync(Npgsql.NpgsqlConnection db, int generation, string title, bool omitExercise = false,
            bool twoJobs = false, byte[]? originalPdf = null, bool dated = false, bool omitProject = false)
    {
        const string producer = "HATVP";
        const string category = "Reconversion professionnelle (agent)";
        const string number = "2024-9999";
        const string opinionOn = "2024-01-15";
        const string officialUrl = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification.pdf";
        const string model = "qualification";
        const string cabinet = "Cabinet du ministre du travail";
        string ForOpinion(string template)
        {
            var text = template.Replace("Directrice", title, StringComparison.Ordinal);
            return dated ? text.Replace("direction", "ministerial_cabinet", StringComparison.Ordinal)
                .Replace("Alpha.", "Alpha du 1er mars 2020 au 1er juin 2021.", StringComparison.Ordinal)
                .Replace("Alpha", cabinet, StringComparison.Ordinal) : text;
        }
        var input = ForOpinion(Input);
        if (twoJobs)
            input = input.Replace("envisage de devenir", "a exerce le poste de", StringComparison.Ordinal);
        var request = JsonSerializer.Serialize(new { model, input, generation });
        var output = JsonNode.Parse(ForOpinion(Output))!;
        var observations = output["observations"]!.AsArray();
        if (dated && generation is 2 or 4)
        {
            var first = observations.Single(item => item!["id"]!.GetValue<string>() == "job")!;
            var precision = generation == 2 ? "day" : "month";
            var prefix = generation == 2 ? "1er " : "";
            first["starts_on"] = JsonSerializer.SerializeToNode(new { raw = prefix + "mars 2020", value = "2020-03-01", precision });
            first["ends_on"] = JsonSerializer.SerializeToNode(new { raw = prefix + "juin 2021", value = "2021-06-01", precision });
            var supports = first["citations"]![1]!["supports"]!.AsArray();
            supports.Add("start");
            supports.Add("end");
        }
        if (omitProject)
            observations.Remove(observations.Single(item => item!["id"]!.GetValue<string>() == "plan"));
        if (twoJobs)
        {
            var second = observations.Single(item => item!["id"]!.GetValue<string>() == "plan")!;
            second["state"] = "exercised";
            second["exercise_period"] = "ended";
            if (!omitExercise)
                observations.Remove(second);
        }
        if (omitExercise)
            observations.Remove(observations.Single(item => item!["id"]!.GetValue<string>() == "job"));
        var response = JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[] { new
            {
                type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = output.ToJsonString() } }
            } }
        });
        var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var excerpt in JsonElement.Parse(input).GetProperty("excerpts").EnumerateArray())
        {
            var text = excerpt.GetProperty("lines")[0].GetProperty("text").GetString()!;
            pdf.AddPage(PageSize.A4).AddText(text, 10, new PdfPoint(40, 750), font);
        }
        var bytes = originalPdf ?? pdf.Build();
        var approvedSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var attemptId = Guid.NewGuid();
        var catalogueBatchId = Guid.NewGuid();
        var proposalBatchId = Guid.NewGuid();
        var requestKey = $"ethics:{number}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(officialUrl)))}";
        var proposalScope = $"{requestKey}:responses:{attemptId:N}";
        var documentVersion = $"responses:2:3:{opinionOn}";
        if (generation == 1)
        {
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
                """, new
            {
                Kind,
                producer,
                category,
                number,
                opinionOn,
                officialUrl,
                LegacyKey,
                catalogueBatchId,
                requestKey,
                EthicsConnector.CatalogueUrl,
                EthicsConnector.TermsUrl
            });
        }

        await db.ExecuteAsync("""
            INSERT INTO knowledge.document_analysis_attempt
                (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                 request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                 budget_day, reserved_cost_usd, status, response_json)
            VALUES (@attemptId, encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @model, 'hatvp-mobility-observations-v4-excerpt-p10-fields-sol',
                    '10', '9', 'test', encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request,
                    @kind, @requestKey, gen_random_uuid(), current_date, 0.01, 'response_received', @response);
            WITH next AS (
                UPDATE ingestion.source SET revision = revision + 1 WHERE key = @kind RETURNING revision
            ), proposal AS (
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                SELECT @kind, @kind || ':' || @proposalScope, @documentVersion || ':capture:' || revision,
                        @producer, 'Avis de qualification', @officialUrl, @TermsUrl, now(), @approvedSha256 FROM next RETURNING id
            )
            INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected,
                                         publication_mode, edition_order, publication_scope)
            SELECT @proposalBatchId, @kind, revision, id, 3, 1, 0, 'snapshot', NULL, @proposalScope
            FROM proposal, next;
            INSERT INTO ingestion.observation
                (batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility, document_references)
            VALUES (@proposalBatchId, 'person:qualification', 'person:qualification', 'person',
                    'Citation fictive', 'assertion', 'restricted', ARRAY[@officialUrl]);
            INSERT INTO knowledge.document_analysis_binding
                (attempt_id, catalogue_observation_id, kind, request_key, input_revision, documentary_generation,
                 document_sha256, document_version, proposal_batch_id)
            SELECT @attemptId, observation_id, @kind, @requestKey, 1, @generation, @approvedSha256, @documentVersion, @proposalBatchId
            FROM ingestion.ethics_opinion_observation;
            INSERT INTO knowledge.enrichment_request
                (kind, request_key, input_revision, priority, documentary_generation)
            VALUES (@kind, @requestKey, 1, 1, @generation)
            ON CONFLICT (kind, request_key) DO UPDATE SET documentary_generation = EXCLUDED.documentary_generation,
                lease_token = NULL, lease_expires_at = NULL;
            UPDATE knowledge.enrichment_request SET continuation = @attemptId::text
            WHERE kind = @kind AND request_key = @requestKey;
            """, new
        {
            Kind,
            generation,
            producer,
            model,
            request,
            response,
            approvedSha256,
            attemptId,
            proposalBatchId,
            requestKey,
            proposalScope,
            documentVersion,
            officialUrl,
            EthicsConnector.TermsUrl
        });
        var approval = Approval(approvedSha256, input, title);
        if (dated)
            approval = approval with { Exercises = [approval.Exercises[0] with { Organization = cabinet }] };
        if (twoJobs)
            approval = approval with
            {
                PublicLines = [1, 2, 3],
                Exercises = omitExercise ? [new("Comptable", "Elle", "Beta", "ended", [3], [3], [3])] : approval.Exercises
            };
        return (requestKey, attemptId, proposalBatchId, bytes, approval);
    }

    [PostgreSqlFact]
    public Task ComplementaryReadingsOfTheSameOpinionKeepBothVerifiedExercises() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var queue = new EnrichmentQueue(dataSource);
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var projection = new IdentityProjection(dataSource);
            byte[]? original = null;
            var proofs = new List<string>();
            for (var generation = 1; generation <= 2; generation++)
            {
                var (key, attempt, _, bytes, approval) = await ArchiveAsync(db, generation, "Directrice",
                    omitExercise: generation == 2, twoJobs: true, originalPdf: original);
                original = bytes;
                proofs.Add($"{key}:responses:{attempt:N}");
                var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, Kind, accepted.Revision), token);
                Assert.Equal(generation, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
                Assert.Equal("unchanged", (await reader.FindAdmissionAsync(key, approval, token))?.Outcome);
                if (generation == 2)
                    Assert.Null(await reader.FindAdmissionAsync(key, approval with { PublicLines = [1, 3] }, token));
            }
            Assert.True(await projection.RebuildAsync(Kind, token));
            Assert.Equal(["Comptable", "Directrice"], (await db.QueryAsync<string>("""
                SELECT edge.title FROM read_model.graph_edge AS edge
                WHERE read_model.ordinary_graph_edge_is_public(edge) ORDER BY 1
                """)).ToArray());
            foreach (var (index, survivor) in new[] { (0, "Comptable"), (1, "Directrice") })
            {
                await using var tx = await db.BeginTransactionAsync();
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @proof)
                    """, new { Kind, Proof = proofs[index] }, tx);
                Assert.Equal(survivor, Assert.Single(await db.QueryAsync<string>("SELECT title FROM read_model.position", transaction: tx)));
                Assert.Equal(survivor, Assert.Single(await db.QueryAsync<string>("""
                    SELECT title FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)
                    """, transaction: tx)));
                await tx.RollbackAsync();
            }
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document",
                "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification.pdf", token);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
        });

    [PostgreSqlFact]
    public Task AnExerciseGainsAndLosesDatedMandateEvidenceWithTheReadingThatProvesIt() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            string? datedProof = null, monthProof = null;
            byte[]? original = null;
            for (var generation = 1; generation <= 4; generation++)
            {
                var (key, attempt, _, bytes, approval) = await ArchiveAsync(db, generation, "Directrice", originalPdf: original, dated: true);
                if (generation == 2)
                    datedProof = $"{key}:responses:{attempt:N}";
                if (generation == 4)
                    monthProof = $"{key}:responses:{attempt:N}";
                original = bytes;
                var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, Kind, accepted.Revision), token);
                Assert.Equal(generation == 1 ? null : "2020-03-01", Assert.Single(await db.QueryAsync<string?>(
                    "SELECT effective_from::text FROM read_model.position")));
                Assert.Equal(generation == 1 ? 0 : 1, await db.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM knowledge.mandate_input WHERE basis = 'Exercise'"));
            }
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document", datedProof!, token);
            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(Kind, token));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.mandate_input"));
            Assert.Equal("2020-03-01", Assert.Single(await db.QueryAsync<string>(
                "SELECT effective_from::text FROM read_model.position")));
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document", monthProof!, token);
            Assert.True(Assert.Single(await db.QueryAsync<bool>(
                "SELECT effective_from IS NULL AND effective_to IS NULL FROM read_model.position")));
            Assert.True(Assert.Single(await db.QueryAsync<bool>("""
                SELECT effective_from IS NULL FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)
                """)));
        });

    [PostgreSqlFact]
    public Task OnlyTheLatestCorrectionCanReplaceThePublishedOpinion() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var queue = new EnrichmentQueue(dataSource);
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var projection = new IdentityProjection(dataSource);

            async Task Publish(int generation, string title)
            {
                var (key, _, _, bytes, approval) = await ArchiveAsync(db, generation, title, omitProject: generation > 1);
                var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                if (generation > 1)
                {
                    Assert.Null(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                    var previous = await db.QuerySingleAsync<string>("""
                        SELECT o.external_id FROM read_model.position p JOIN ingestion.observation o ON o.id = p.observation_id
                        """);
                    approval = approval with { Exercises = [approval.Exercises[0] with { Replaces = previous }] };
                }
                var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, Kind, accepted.Revision), token);
                Assert.Equal(title, await db.QuerySingleAsync<string>("""
                    SELECT edge.title FROM read_model.graph_edge AS edge
                    WHERE read_model.ordinary_graph_edge_is_public(edge)
                    """));
            }

            await Publish(1, "Directrice");
            const string composite = "previous-composite-office";
            await db.ExecuteAsync("""
                INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                SELECT observation_id, 'observation', @composite FROM read_model.position
                """, new { composite });
            var pending = await ArchiveAsync(db, 2, "Responsable", omitExercise: true);
            var old = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, pending.Key));
            var late = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                await reader.ReadArchivedAsync(old, pending.Approval.DocumentSha256, token));
            Assert.Null(await reader.AcceptAsync(old, pending.Approval, late, [0], token));
            Assert.Null(await reader.AcceptAsync(old, pending.Approval, late, pending.Bytes, token));
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));

            await Publish(3, "Presidente");
            Assert.Null(await reader.AcceptAsync(old, pending.Approval, late, pending.Bytes, token));
            Assert.Equal("Presidente", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET documentary_generation = 2;
                UPDATE knowledge.enrichment_request SET continuation = @Attempt::text;
                """, new { pending.Attempt });
            var retry = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, pending.Key));
            Assert.Null(await reader.ReadArchivedAsync(retry, pending.Approval.DocumentSha256, token));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            Assert.True(await projection.RebuildAsync(Kind, token));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.graph_edge
                JOIN ingestion.observation_withdrawal_key USING (observation_id)
                WHERE scope = 'observation' AND external_id = @composite
                """, new { composite }));
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "observation", composite, token);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            Assert.Null(await reader.ReadArchivedAsync(retry, pending.Approval.DocumentSha256, token));
        });

    [PostgreSqlFact]
    public Task ASurvivingBindingKeepsItsPrivateWithdrawalKey() =>
        WithDatabase(async (dataSource, db) =>
        {
            var (_, _, proposal, _, _) = await ArchiveAsync(db, 1, "Directrice");
            await db.ExecuteAsync("""
                INSERT INTO knowledge.document_analysis_binding (
                    attempt_id, catalogue_observation_id, kind, request_key, input_revision,
                    documentary_generation, document_sha256, document_version, proposal_batch_id)
                SELECT attempt_id, catalogue_observation_id, kind, request_key, input_revision,
                       2, document_sha256, document_version, proposal_batch_id
                FROM knowledge.document_analysis_binding;
                UPDATE knowledge.document_analysis_binding SET withdrawn_at = now() WHERE documentary_generation = 1;
                """);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM ingestion.observation WHERE batch_id = @proposal", new { proposal }));

            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "observation", "person:qualification", CancellationToken.None);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT payload_redacted_at IS NOT NULL AND response_json IS NULL
                    AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @proposal)
                    AND NOT EXISTS (SELECT FROM knowledge.document_analysis_binding WHERE withdrawn_at IS NULL)
                FROM knowledge.document_analysis_attempt
                """, new { proposal }));
        });

    [PostgreSqlFact]
    public Task ArchivedOpinionRequiresCurrentLeaseAndCatalogueAndIsRedactedOnWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            var (requestKey, attemptId, proposalBatchId, bytes, approval) = await ArchiveAsync(db, 1, "Directrice");
            var approvedSha256 = approval.DocumentSha256;
            var token = CancellationToken.None;
            var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(Kind, token, requestKey));
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Equal(attemptId, capture.Analysis.AttemptId);
            Assert.Null(await reader.AcceptAsync(claim, approval, capture, [0], token));
            Assert.Null(await reader.ReadArchivedAsync(claim, new string('b', 64), token));
            Assert.Null(await reader.ReadArchivedAsync(claim with { LeaseToken = Guid.NewGuid() }, approvedSha256, token));
            Assert.Null(await reader.ReadArchivedAsync(claim with { DocumentaryGeneration = 2 }, approvedSha256, token));
            await db.ExecuteAsync("UPDATE ingestion.source SET revision = 2 WHERE key = 'ethics'");
            Assert.Null(await reader.ReadArchivedAsync(claim, approvedSha256, token));
            Assert.Null(await reader.AcceptAsync(claim, approval, capture, bytes, token));
            await db.ExecuteAsync("UPDATE ingestion.source SET revision = 1 WHERE key = 'ethics'");

            const string erased = """
                SELECT attempt.request_json IS NULL AND attempt.response_json IS NULL AND attempt.payload_redacted_at IS NOT NULL
                    AND binding.withdrawn_at IS NOT NULL
                    AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = @proposalBatchId)
                FROM knowledge.document_analysis_attempt AS attempt
                JOIN knowledge.document_analysis_binding AS binding ON binding.attempt_id = attempt.id
                WHERE attempt.id = @attemptId
                """;
            var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
            Assert.Equal("accepted", accepted.Outcome);
            var batch = accepted.BatchId!.Value;
            var positions = (await db.QueryAsync<(string Title, string Status, string Person, string Visibility, string Locator)>("""
                SELECT p.title, p.temporal_status, p.person_key, o.visibility, o.locator
                FROM ingestion.position_observation p JOIN ingestion.observation o ON o.id = p.observation_id
                WHERE p.batch_id = @batch
                """, new { batch })).ToList();
            var job = Assert.Single(positions, p => p.Visibility == "public");
            var plan = Assert.Single(positions, p => p.Visibility == "restricted");
            Assert.Equal("Directrice", job.Title);
            Assert.Equal("planned", plan.Status);
            Assert.Equal(job.Person, plan.Person);
            Assert.Contains("page 2", job.Locator);
            Assert.Contains("page 3", plan.Locator);

            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(batch, Kind, accepted.Revision), token);
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.identity"));
            var replay = await reader.QualifyAsync(requestKey, approval, token);
            Assert.Equal(batch, replay?.BatchId);
            Assert.Equal("unchanged", replay?.Outcome);
            Assert.Null(await reader.QualifyAsync(requestKey, approval with { Exercises = [] }, token));
            Assert.Null(await reader.QualifyAsync(requestKey, approval with { PublicLines = [1] }, token));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

            await using (var transaction = await db.BeginTransactionAsync())
            {
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'observation', 'person:qualification')
                    """, new { Kind }, transaction);
                Assert.True(await db.QuerySingleAsync<bool>(erased, new { attemptId, proposalBatchId }, transaction));
                Assert.False(await db.QuerySingleAsync<bool>("""
                    SELECT visible FROM knowledge.published_revision WHERE source = @Kind AND scope = @requestKey
                    """, new { Kind, requestKey }, transaction));
                await transaction.RollbackAsync();
            }

            var reading = await db.QuerySingleAsync<long>("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256, analysis_input)
                SELECT d.source, @Kind || ':' || @requestKey, 'reading:1', d.producer, d.title, d.url, d.license, now(), d.sha256,
                       jsonb_build_object('Contract', 'document-v1', 'CatalogueKey', @requestKey, 'CatalogueSha256', repeat('a', 64),
                                          'Passages', jsonb_build_array('Extrait'),
                                          'Aliases', '[]'::jsonb, 'Groups', '[]'::jsonb)
                FROM ingestion.document d JOIN ingestion.batch b ON b.document_id = d.id WHERE b.id = @batch
                RETURNING id
                """, new { Kind, requestKey, batch });
            await new SnapshotStore(dataSource).WithdrawAsync("ethics", "observation", LegacyKey, token);
            Assert.True(await db.QuerySingleAsync<bool>(
                "SELECT analysis_input IS NULL FROM ingestion.document WHERE id = @reading", new { reading }));
            Assert.False(await new IdentityProjection(dataSource).RebuildAsync(Kind, token));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            Assert.Null(await reader.FindAdmissionAsync(requestKey, approval, token));
            Assert.True(await db.QuerySingleAsync<bool>(erased, new { attemptId, proposalBatchId }));
        });
}
