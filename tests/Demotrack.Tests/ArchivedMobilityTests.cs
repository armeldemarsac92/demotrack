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
using Microsoft.Extensions.Configuration;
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

    private static string WithHeader(string input, string number = "2024-9999", string date = "2024-01-15") =>
        input.Replace("Camille Exemple.", $"Avis {number} du {date}. Camille Exemple.", StringComparison.Ordinal);

    private static JsonNode WithHeader(JsonNode result, string number = "2024-9999", string date = "2024-01-15")
    {
        result["header"] = JsonSerializer.SerializeToNode(new { number, on = date, line_id = 1, quote = $"Avis {number} du {date}." });
        return result;
    }

    [Fact]
    public void MetadataCannotSubstituteForTheCitedOpinionHeader()
    {
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(WithHeader(Input)),
            JsonElement.Parse(WithHeader(JsonNode.Parse(Output)!).ToJsonString()));
        Assert.True(MobilityAdmission.MatchesHeader(analysis));
        Assert.False(MobilityAdmission.MatchesHeader(analysis with { Input = JsonElement.Parse(Input) }));
        Assert.False(MobilityAdmission.MatchesHeader(analysis with { Input = JsonElement.Parse(WithHeader(Input, "2024-1000")) }));
    }

    private static MobilityApproval Approval(string sha, string input = Input, string title = "Directrice") => new(sha,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))),
        "Camille Exemple", [1, 2], [new(title, "Elle", "Alpha", "ended", [2], [2], [2])]);

    [Fact]
    public void MereMentionOfAnActDoesNotProveAppointment()
    {
        var input = Input.Replace("chez Alpha.", "chez Alpha. Voir aussi JORFTEXT000000000001.", StringComparison.Ordinal);
        var analysis = new ArchivedDocumentAnalysis(Guid.NewGuid(), JsonElement.Parse(input), JsonElement.Parse(Output));
        var admitted = MobilityAdmission.Read(analysis, "fixture", Approval("fixture", input));
        Assert.Empty(Assert.Single(admitted!.OfType<PositionObservation>(), job => job.Evidence.IsPublic).Evidence.References);
    }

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
            bool twoJobs = false, byte[]? originalPdf = null, bool dated = false, bool omitProject = false,
            string number = "2024-9999", string opinionOn = "2024-01-15",
            string officialUrl = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification.pdf",
            string? earlierCitation = null, bool seedResponse = true, bool alternateCitations = false,
            string? changedPeriod = null, string? proposedType = null)
    {
        const string producer = "HATVP";
        const string category = "Reconversion professionnelle (agent)";
        var model = earlierCitation is null ? "qualification" : LunaResponses.Model;
        const string cabinet = "Cabinet du ministre du travail";
        string ForOpinion(string template)
        {
            var text = template.Replace("Directrice", title, StringComparison.Ordinal);
            if (alternateCitations)
                return text.Replace("direction", "administrative_assignment", StringComparison.Ordinal)
                    .Replace("a eu le poste", "occupe le poste", StringComparison.Ordinal)
                    .Replace("Alpha", cabinet, StringComparison.Ordinal).Replace("ended", "current", StringComparison.Ordinal);
            return dated ? text.Replace("direction", "ministerial_cabinet", StringComparison.Ordinal)
                .Replace("Alpha.", "Alpha du 1er mars 2020 au 1er juin 2021.", StringComparison.Ordinal)
                .Replace("Alpha", cabinet, StringComparison.Ordinal) : text;
        }
        var input = ForOpinion(Input).Replace("2024-9999", number, StringComparison.Ordinal)
            .Replace("2024-01-15", opinionOn, StringComparison.Ordinal);
        if (alternateCitations)
        {
            var excerpts = JsonNode.Parse(input)!;
            excerpts["excerpts"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                page = 4,
                lines = new[] { new { id = 4, start_utf8_offset = 0, text = "Camille Exemple. " + earlierCitation } }
            }));
            excerpts["excerpts"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                page = 5,
                lines = new[] { new { id = 5, start_utf8_offset = 0,
                    text = $"Elle occupe le poste de {title} au {cabinet} par acte de nomination JORFTEXT000000000001." } }
            }));
            input = excerpts.ToJsonString();
        }
        else if (earlierCitation is not null)
            input = input.Replace("Camille Exemple.", "Camille Exemple. " + earlierCitation, StringComparison.Ordinal);
        if (twoJobs)
            input = input.Replace("envisage de devenir", "a exerce le poste de", StringComparison.Ordinal);
        var output = JsonNode.Parse(ForOpinion(Output))!;
        if (!seedResponse || earlierCitation is not null)
        {
            input = WithHeader(input, number, opinionOn);
            WithHeader(output, number, opinionOn);
        }
        var request = JsonSerializer.Serialize(new { model, input, generation });
        var observations = output["observations"]!.AsArray();
        if (changedPeriod is not null || proposedType is not null)
        {
            var job = observations.Single(item => item!["id"]!.GetValue<string>() == "job")!;
            if (changedPeriod is not null)
                job["exercise_period"] = changedPeriod;
            if (proposedType is not null)
                job["classification"] = JsonSerializer.SerializeToNode(new { label = proposedType });
        }
        if (earlierCitation is not null && (!alternateCitations || generation == 2))
            observations[0]!["prior_opinions"] = JsonSerializer.SerializeToNode(new[]
            {
                new { number = "2024-9999", on = "15 janvier 2024", quote = earlierCitation }
            });
        if (alternateCitations && generation == 2)
        {
            output["coverage"]!["pages"] = JsonNode.Parse("[1,2,3,4,5]");
            observations[0]!["citations"]!.AsArray().Add(JsonNode.Parse("""{"line_id":4}"""));
            observations[1]!["citations"]![0]!["line_id"] = 5;
            var job = observations.Single(item => item!["id"]!.GetValue<string>() == "job")!;
            job["appointment_id"] = "JORFTEXT000000000001";
            job["citations"]![1]!["line_id"] = 5;
            job["citations"]!.AsArray().Add(JsonNode.Parse("""{"line_id":4,"supports":["holder"]}"""));
        }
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
                INSERT INTO ingestion.source AS source (key, revision) VALUES ('ethics', 1), (@kind, 0)
                ON CONFLICT (key) DO UPDATE SET revision = EXCLUDED.revision WHERE source.revision = 0;
                WITH catalogue AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('ethics', 'ethics:catalogue', '1', @producer, 'Catalogue de qualification', @CatalogueUrl,
                            @TermsUrl, now(), repeat('a', 64)) RETURNING id
                )
                INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
                SELECT @catalogueBatchId, 'ethics', 1, id, 1, 1, 0 FROM catalogue;
                INSERT INTO knowledge.source_projection (source, revision) VALUES ('ethics', 1);
                INSERT INTO knowledge.snapshot_publication (batch_id) VALUES (@catalogueBatchId);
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

        if (seedResponse)
            await db.ExecuteAsync("""
            INSERT INTO knowledge.document_analysis_attempt
                (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                 request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                 budget_day, reserved_cost_usd, status, response_json)
            VALUES (@attemptId, encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @model, @contract, @prompt, @schema,
                    'test', encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request,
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
            SELECT @attemptId, e.observation_id, @kind, @requestKey, b.revision, @generation, @approvedSha256, @documentVersion, @proposalBatchId
            FROM ingestion.ethics_opinion_observation e JOIN ingestion.batch b ON b.id = e.batch_id
            JOIN ingestion.source s ON (s.key, s.revision) = (b.source, b.revision)
            WHERE e.reference_url = @officialUrl;
            INSERT INTO knowledge.enrichment_request
                (kind, request_key, input_revision, priority, documentary_generation)
            SELECT @kind, @requestKey, revision, 1, @generation FROM ingestion.source WHERE key = 'ethics'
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
                contract = earlierCitation is null ? "hatvp-mobility-observations-v4-excerpt-p10-fields-sol" :
                HatvpMobilityOpinionEnrichment.LunaContract,
                prompt = earlierCitation is null ? "10" : "12",
                schema = earlierCitation is null ? "9" : "10",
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
        if (changedPeriod is not null)
            approval = approval with { Exercises = [approval.Exercises[0] with { Period = changedPeriod }] };
        if (alternateCitations)
            approval = approval with
            {
                PublicLines = [1, 2, 4, 5],
                Exercises = generation == 2
                    ? [new(title, "Elle", cabinet, "current", [5], [5], [5], AppointmentId: "JORFTEXT000000000001")]
                    : [new(title, "Elle", cabinet, "current", [2], [2], [2])]
            };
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
    public Task AuthorizedWorkerReusesAnArchivedOpinionWithoutAProviderSubmission() =>
        WithDatabase(async (dataSource, db) =>
        {
            var (key, _, _, bytes, approval) = await ArchiveAsync(db, 1, "Directrice");
            var settings = RuntimeSettings(key, approval, new string('a', 64));
            settings[MobilityOpinionReading.Transfers + ":0:MayPublish"] = "false";
            var provider = new OpinionDocument(bytes);
            var empty = new ConfigurationBuilder().Build();
            Assert.Equal("idle", await new MobilityOpinionReading(dataSource, provider, empty).RunAsync(CancellationToken.None));
            Assert.Equal(0, provider.Requests);
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var worker = new MobilityOpinionReading(dataSource, provider, config);
            Assert.Equal("read-only", await worker.RunAsync(CancellationToken.None));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            config[MobilityOpinionReading.Transfers + ":0:MayPublish"] = "true";
            Assert.Equal("accepted", await worker.RunAsync(CancellationToken.None));
            var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("""
                SELECT id, revision FROM ingestion.batch b JOIN knowledge.document_analysis_binding d ON d.admitted_batch_id = b.id
                WHERE d.mobility_release
                """);
            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(batch, Kind, revision), CancellationToken.None);
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));
            Assert.Equal("idle", await worker.RunAsync(CancellationToken.None));
            Assert.Equal(2, provider.Requests);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

            provider.Available = false;
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE kind = @Kind", new { Kind });
            Assert.Equal("document-unavailable", await worker.RunAsync(CancellationToken.None));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
            provider.Available = true;
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE kind = @Kind", new { Kind });
            Assert.Equal("unchanged", await worker.RunAsync(CancellationToken.None));
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));

            // Omission leaves the first opinion published, including its availability checks.
            var catalogue = new SourceDocument("ethics:catalogue:" + new string('b', 64), "HATVP", "Délibérations et avis",
                "table-deliberations", EthicsConnector.CatalogueUrl, "Catalogue de qualification",
                DateTimeOffset.UtcNow.ToString("O"), null, "consulter-les-deliberations-et-avis", EthicsConnector.TermsUrl, new string('b', 64));
            const string other = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/another.pdf";
            var import = new EthicsObservations(new EthicsConnector(provider, TimeProvider.System), dataSource);
            var edition = await import.AcceptAsync([new EthicsOpinion("ethics:2024-10000:" + DocumentExtraction.Digest(other),
                "2024-10000", "2024-02-19", "Reconversion professionnelle (agent)", null, catalogue, "Ligne 1", other)], default);
            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(edition.BatchId!.Value,
                EthicsConnector.Source, edition.Revision), default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
            provider.Available = false;
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE kind = @Kind", new { Kind });
            Assert.Equal("document-unavailable", await worker.RunAsync(default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

            provider.Available = true;
            config[MobilityOpinionReading.Readings + ":0:Approval"] = JsonSerializer.Serialize(approval with { PublicLines = [1] });
            await db.ExecuteAsync("UPDATE knowledge.document_availability SET checked_at = now() - interval '2 days'");
            Assert.Equal("idle", await worker.RunAsync(default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        });

    [PostgreSqlFact]
    public Task ASecondReadingCannotChangeTheStatusOrClassificationOfTheSameExercise() =>
        VerifyStableClassification(false);

    [PostgreSqlFact]
    public Task ASecondReadingCannotReclassifyTheOriginalProofOfAnUntypedRole() =>
        VerifyStableClassification(true);

    private static Task VerifyStableClassification(bool generic) =>
        WithDatabase(async (dataSource, db) =>
        {
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            byte[]? pdf = null;
            for (var generation = 1; generation <= 3; generation++)
            {
                var (key, _, _, bytes, approval) = await ArchiveAsync(db, generation, "Directrice", originalPdf: pdf,
                    changedPeriod: generation == 2 ? "current" : null,
                    proposedType: generic ? generation == 3 ? "Directrice" : "Fonction déclarée"
                        : generation == 3 ? "Fonction déclarée" : null);
                pdf = bytes;
                var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(Kind, default, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, default));
                var accepted = await reader.AcceptAsync(claim, approval, capture, bytes, default);
                if (generation == 1)
                    await new IdentityProjection(dataSource).ProjectAsync(
                        ObservationBatchAccepted.Create(accepted!.BatchId!.Value, Kind, accepted.Revision), default);
                else
                    Assert.Null(accepted);
            }
            Assert.Equal(("ended", generic ? "documented_position" : "direction"), await db.QuerySingleAsync<(string, string)>(
                "SELECT temporal_status, position_kind FROM read_model.position"));
        });

    [PostgreSqlFact]
    public Task AWithdrawalAfterReservationPreventsTransferAndReleasesTheCost() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var (key, _, _, pdf, approval) = await ArchiveAsync(db, 1, "Directrice", seedResponse: false);
            var config = OnlineSettings(key, approval, WithHeader(Input));
            using var replies = new BatchReplies(WithHeader(JsonNode.Parse(Output)!).ToJsonString());
            using var provider = new OpinionDocument(pdf, replies);
            var worker = new MobilityOpinionReading(dataSource, provider, config);
            Assert.Equal("openai-batch", await worker.RunAsync(token));
            Assert.Equal(0, replies.Calls);

            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document", approval.DocumentSha256, token);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.prevention_proof"));
            await DrainAsync(dataSource, provider, config);
            Assert.Equal(0, replies.Calls);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT settled_cost_usd = 0 AND request_json IS NULL AND remote_batch_id IS NULL
                FROM knowledge.document_analysis_attempt
                """));
        });

    [Fact]
    public void LocalRecoveryCannotScheduleExternalReadings()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config[MobilityOpinionReading.Readings + ":0:Id"] = "reference";
        Assert.Contains(EnrichmentCatalog.Scheduled(config), job => job.Kind == Kind);
        config["Sync:Enabled"] = "false";
        Assert.Empty(EnrichmentCatalog.Scheduled(config));
        config["Sync:Enabled"] = "true";
        config["Sync:Sources:ethics"] = "false";
        Assert.DoesNotContain(EnrichmentCatalog.Scheduled(config), job => job.Kind == Kind);
    }

    [PostgreSqlFact]
    public Task AuthorizedLunaReadingUsesTheSharedAnalysisStoreAndAdmitsOnlyTheExercise() =>
        WithDatabase(async (dataSource, db) =>
        {
            var (key, _, _, pdf, approval) = await ArchiveAsync(db, 1, "Directrice", seedResponse: false);
            var config = OnlineSettings(key, approval, WithHeader(Input));
            var transfer = MobilityOpinionReading.Transfers + ":0:";
            config[transfer + "MayUpload"] = "false";
            using var replies = new BatchReplies(WithHeader(JsonNode.Parse(Output)!).ToJsonString());
            using var provider = new OpinionDocument(pdf, replies);
            var worker = new MobilityOpinionReading(dataSource, provider, config);
            Assert.Equal("transfer-pending", await worker.RunAsync(default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            config[transfer + "MayUpload"] = "true";
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE kind = @Kind", new { Kind });
            Assert.Equal("openai-batch", await worker.RunAsync(default));
            Assert.Equal(0, replies.Calls);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT sum(reserved_usd) > 0 AND sum(settled_usd) = 0 FROM knowledge.document_analysis_daily_budget"));
            await DrainAsync(dataSource, provider, config);
            Assert.Equal("accepted", await worker.RunAsync(default));
            var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("""
                SELECT id, revision FROM ingestion.batch b JOIN knowledge.document_analysis_binding d ON d.admitted_batch_id = b.id
                WHERE d.mobility_release
                """);
            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(batch, Kind, revision), CancellationToken.None);
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));
            Assert.Equal("idle", await worker.RunAsync(CancellationToken.None));
            Assert.Equal(3, provider.Requests);
            Assert.Equal(1, replies.Calls);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT sum(reserved_usd) = 0 AND sum(settled_usd) > 0 FROM knowledge.document_analysis_daily_budget"));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT model = 'gpt-6-luna' AND settled_cost_usd IS NOT NULL AND status = 'response_received'
                FROM knowledge.document_analysis_attempt
                """));
        });

    [PostgreSqlFact]
    public Task BlindAuthorizedReadingsAdmitOnlyAnAgreedExerciseAndShareCompatibleCache() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            var (key, _, _, pdf, approval) = await ArchiveAsync(db, 1, "Directrice", twoJobs: true, seedResponse: false);
            var input = WithHeader(Input).Replace("envisage de devenir", "a exerce le poste de", StringComparison.Ordinal);
            var config = OnlineSettings(key, approval, input);
            var reading = MobilityOpinionReading.Readings + ":0:";
            var transfer = MobilityOpinionReading.Transfers + ":0:";
            config[reading + "Approval"] = null;
            var permission = new MobilityAttestationPermission([1, 2, 3], ["holder", "role", "organization", "modality", "classification"]);
            config[reading + "Attestation"] = JsonSerializer.Serialize(permission);
            List<JsonElement> bodies = [];
            using var replies = new BatchReplies(body =>
            {
                bodies.Add(body.Clone());
                var result = WithHeader(JsonNode.Parse(Output)!);
                var second = result["observations"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == "plan")!;
                second["state"] = "exercised";
                second["exercise_period"] = bodies.Count == 1 ? "ended" : "current";
                return result.ToJsonString();
            });
            using var provider = new OpinionDocument(pdf, replies);
            var worker = new MobilityOpinionReading(dataSource, provider, config);
            config[transfer + "Reference"] = null;
            Assert.Equal("idle", await worker.RunAsync(token));
            Assert.Empty(bodies);
            Assert.Equal(0, provider.Requests);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            config[transfer + "Reference"] = "qualification";
            config[transfer + "MayPublish"] = "false";
            Assert.Equal("read-only", await worker.RunAsync(token));
            Assert.Empty(bodies);
            config[transfer + "MayPublish"] = "true";
            Assert.Equal("openai-batch", await worker.RunAsync(token));
            await DrainAsync(dataSource, provider, config);
            Assert.Equal("openai-batch", await worker.RunAsync(token));
            Assert.Single(bodies);

            // Revoke the upload authorization after reserving the independent reading.
            config[transfer + "MayUpload"] = "false";
            await DrainAsync(dataSource, provider, config);
            Assert.Single(bodies);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_remote_batch"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            config[transfer + "MayUpload"] = "true";
            Assert.Equal("openai-batch", await worker.RunAsync(token));
            await DrainAsync(dataSource, provider, config);
            Assert.Equal("accepted", await worker.RunAsync(token));
            Assert.Equal(2, replies.Calls);
            Assert.All(bodies, body => Assert.Equal(input, body.GetProperty("input").GetString()));
            Assert.Equal(2, bodies.Select(body => body.GetProperty("instructions").GetString()).Distinct().Count());
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE model = 'gpt-6-luna' AND settled_cost_usd IS NOT NULL AND status = 'response_received'
                """));
            await Project();
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));

            // Reissue the exact rights in a different order with no provider credentials.
            config[reading + "Attestation"] = JsonSerializer.Serialize(permission with { PublicLines = [3, 2, 1] });
            config["Canonical:DocumentAnalysis:Region"] = null;
            config["Canonical:DocumentAnalysis:ProjectId"] = null;
            config["OPENAI_API_KEY"] = null;
            config[transfer + "MayUpload"] = "false";
            Assert.Equal("accepted", await worker.RunAsync(token));
            await Project();
            Assert.Equal(2, replies.Calls);
            Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));

            var first = await db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.document_analysis_attempt WHERE contract_version = @FirstContract
                """, new { MobilityReadingInstructions.FirstContract });
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document", $"{key}:responses:{first:N}", token);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt WHERE payload_redacted_at IS NOT NULL
                """));

            async Task Project()
            {
                var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("""
                    SELECT b.id, b.revision FROM ingestion.batch b
                    JOIN ingestion.source_scope s ON (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision)
                    JOIN knowledge.document_analysis_binding d ON d.admitted_batch_id = b.id
                    WHERE d.mobility_release AND d.mobility_attestation_binding_id IS NOT NULL
                    """);
                await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(batch, Kind, revision), token);
            }
        });

    [Fact]
    public void AmbiguousAttestationDoesNotInvalidateAnIndependentExercise()
    {
        var input = JsonElement.Parse(WithHeader(Input).Replace("envisage de devenir", "a exerce le poste de", StringComparison.Ordinal));
        var first = WithHeader(JsonNode.Parse(Output)!);
        var second = first["observations"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == "plan")!;
        second["state"] = "exercised";
        second["exercise_period"] = "ended";
        var witness = first.DeepClone();
        var ambiguous = second.DeepClone();
        ambiguous["id"] = "uncertain-exercise";
        ambiguous["exercise_period"] = "current";
        ambiguous["uncertainty"] = "Épisode incertain";
        witness["observations"]!.AsArray().Add(ambiguous);
        var reading = new ArchivedDocumentAnalysis(Guid.NewGuid(), input, JsonSerializer.SerializeToElement(first));
        var attestation = new ArchivedDocumentAnalysis(Guid.NewGuid(), input, JsonSerializer.SerializeToElement(witness));
        var rights = new MobilityAttestationPermission([1, 2, 3], ["holder", "role", "organization", "modality", "classification"]);
        var result = MobilityAdmission.Attest(reading, attestation, "fixture", "fixture", rights);
        Assert.Equal("Directrice", Assert.Single(result!.Observations.OfType<PositionObservation>()).Title);
        Assert.Null(MobilityAdmission.Attest(reading, attestation, "fixture", "fixture", rights with { PublicLines = [1] }));
        Assert.Null(MobilityAdmission.Attest(reading, reading, "fixture", "fixture", rights));
    }

    private static Dictionary<string, string?> RuntimeSettings(string key, MobilityApproval approval, string destination) => new()
    {
        [MobilityOpinionReading.Readings + ":0:Id"] = key,
        [MobilityOpinionReading.Readings + ":0:Sha256"] = approval.DocumentSha256,
        [MobilityOpinionReading.Readings + ":0:InputSha256"] = approval.InputSha256,
        [MobilityOpinionReading.Readings + ":0:Approval"] = JsonSerializer.Serialize(approval),
        [MobilityOpinionReading.Transfers + ":0:Id"] = key,
        [MobilityOpinionReading.Transfers + ":0:Sha256"] = approval.DocumentSha256,
        [MobilityOpinionReading.Transfers + ":0:Destination"] = destination,
        [MobilityOpinionReading.Transfers + ":0:Reference"] = "qualification",
        [MobilityOpinionReading.Transfers + ":0:MayPublish"] = "true"
    };

    private static IConfiguration OnlineSettings(string key, MobilityApproval approval, string input)
    {
        var settings = RuntimeSettings(key, approval, DocumentExtraction.Digest("Europe:qualification-project"));
        settings["Canonical:DocumentAnalysis:Region"] = "Europe";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification-project";
        settings["OPENAI_API_KEY"] = "fixture";
        settings[MobilityOpinionReading.Readings + ":0:Input"] = input;
        settings[MobilityOpinionReading.Transfers + ":0:MayUpload"] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static async Task DrainAsync(Npgsql.NpgsqlDataSource dataSource, OpinionDocument provider, IConfiguration config)
    {
        using var http = provider.CreateClient(nameof(LunaResponses));
        var luna = LunaResponses.Create(http, config)!;
        await BatchReplies.DrainAsync(dataSource, luna, MobilityAnalysisBinding.BatchSource(config));
    }

    private sealed class OpinionDocument(byte[] bytes, BatchReplies? replies = null) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }
        public bool Available { get; set; } = true;
        public HttpClient CreateClient(string name)
        {
            Assert.True(name == EthicsConnector.Source || replies is not null && name == nameof(LunaResponses));
            return new HttpClient(name == EthicsConnector.Source ? this : replies!, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (!Available)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = request });
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(bytes)
            };
            response.Content.Headers.ContentType = new("application/pdf");
            return Task.FromResult(response);
        }
    }

    [PostgreSqlFact]
    public Task ANamedCitationRequiresBothPublishedOpinionsAndTheirCurrentCatalogueEntries() =>
        CheckNamedCitationAsync(withdrawResponse: false);

    [PostgreSqlFact]
    public Task ANamedCitationIsRetiredWhenAPrivateResponseIsWithdrawn() =>
        CheckNamedCitationAsync(withdrawResponse: true);

    private static Task CheckNamedCitationAsync(bool withdrawResponse) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string earlierUrl = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification.pdf";
            const string laterUrl = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/qualification-later.pdf";
            const string category = "Reconversion professionnelle (agent)";
            const string laterNumber = "2024-10000";
            const string laterDate = "2024-03-15";
            var token = CancellationToken.None;
            var projection = new IdentityProjection(dataSource);
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var queue = new EnrichmentQueue(dataSource);

            async Task Admit(string key, byte[] pdf, MobilityApproval approval)
            {
                var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                var admitted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, pdf, token));
                await projection.ProjectAsync(ObservationBatchAccepted.Create(admitted.BatchId!.Value, Kind, admitted.Revision), token);
            }

            var earlier = await ArchiveAsync(db, 1, "Directrice");
            await Admit(earlier.Key, earlier.Bytes, earlier.Approval);
            var secondKey = "ethics:" + laterNumber + ":" + DocumentExtraction.Digest(laterUrl);
            var catalogue = new SourceDocument("ethics:catalogue:" + new string('b', 64), "HATVP", "Délibérations et avis",
                "table-deliberations", EthicsConnector.CatalogueUrl, "Catalogue de qualification",
                DateTimeOffset.UtcNow.ToString("O"), null, "consulter-les-deliberations-et-avis", EthicsConnector.TermsUrl, new string('b', 64));
            using var provider = new OpinionDocument([]);
            var import = new EthicsObservations(new EthicsConnector(provider, TimeProvider.System), dataSource);
            var edition = await import.AcceptAsync([
                new EthicsOpinion(earlier.Key, "2024-9999", "2024-01-15", category, null, catalogue, "Ligne 1", earlierUrl),
                new EthicsOpinion(secondKey, laterNumber, laterDate, category, null, catalogue, "Ligne 2", laterUrl)
            ], token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(edition.BatchId!.Value, EthicsConnector.Source, edition.Revision), token);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            // A separate publication can cite the same admitted opinion without
            // importing any catalogue- or PDF-specific identifier for the person.
            var cited = new ActIdentifier("hatvp-mobility-opinion", "2024-9999", new DateOnly(2024, 1, 15));
            var report = new ActIdentifier("commission", "7", new DateOnly(2024, 2, 1));
            var source = new ObservationDocument("rapport", "1", "Commission", "Rapport",
                "https://example.test/rapport", "Test", DateTimeOffset.UtcNow, report.IssuedOn, new string('c', 64));
            var holder = new PersonObservation(new("avis", "page 4", "official_record", report.IssuedOn, [cited.Key]),
                "titulaire", "Camille", "Exemple", NamedAct: new(report, "subject", [cited]));
            var store = new SnapshotStore(dataSource);
            var accepted = await store.AcceptAsync(new("commission", source, [holder], 1, 0, new Dictionary<string, int>()), token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, "commission", accepted.Revision), token);
            Assert.Equal((Kind, "commission", cited.Key), await db.QuerySingleAsync<(string, string, string)>("""
                SELECT a.source, b.source, c.reference_id FROM read_model.cited_identity c
                JOIN knowledge.identity a ON a.id = c.canonical_id
                JOIN knowledge.identity b ON b.id = c.alias_id
                WHERE c.method = 'named_document_citation'
                """));
            await store.WithdrawAsync("commission", "observation", "avis", token);

            var later = await ArchiveAsync(db, 2, "Directrice", number: laterNumber, opinionOn: laterDate, officialUrl: laterUrl,
                earlierCitation: "Vu l'avis nº 2024-9999 du 15 janvier 2024 relatif au projet de reconversion professionnelle de Madame Camille Exemple ;");
            await Admit(later.Key, later.Bytes, later.Approval);
            Assert.True(await projection.RebuildAsync(Kind, token));
            Assert.Equal("hatvp-mobility-opinion:2024-9999:2024-01-15", await db.QuerySingleAsync<string>("""
                SELECT reference_id FROM read_model.cited_identity WHERE method = 'named_document_citation'
                """));
            if (withdrawResponse)
                await store.WithdrawAsync(Kind, "document", $"{earlier.Key}:responses:{earlier.Attempt:N}", token);
            else
                await store.WithdrawAsync(EthicsConnector.Source, "observation", earlier.Key, token);
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.identity_candidate
                               WHERE method = 'named_document_citation' AND state = 'confirmed')
                """));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'
                """));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        });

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
                    omitExercise: generation == 2, twoJobs: true, originalPdf: original, proposedType: "Directrice");
                original = bytes;
                proofs.Add($"{key}:responses:{attempt:N}");
                var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, Kind, accepted.Revision), token);
                Assert.Equal(generation, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
                Assert.Contains(await PositionTypeCatalog.ReadAsync(db, null, token), type => type.Label == "Directrice");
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
                Assert.Equal(survivor == "Directrice", (await PositionTypeCatalog.ReadAsync(db, tx, token))
                    .Any(type => type.Label == "Directrice"));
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
    public Task CitationsOfAnExerciseFollowItsIndependentReadings() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string citation = "Vu l'avis nº 2024-9999 du 15 janvier 2024 relatif au projet de reconversion professionnelle de Madame Camille Exemple ;";
            const string namedReference = "hatvp-mobility-opinion:2024-9999:2024-01-15";
            const string jorfReference = "https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000000000001";
            var token = CancellationToken.None;
            var reader = new HatvpMobilityOpinionEnrichment(dataSource);
            var projection = new IdentityProjection(dataSource);
            var proofs = new List<string>();
            byte[]? original = null;

            async Task Publish(int generation)
            {
                var (key, attempt, _, bytes, approval) = await ArchiveAsync(db, generation, "Directrice",
                    originalPdf: original, number: "2024-10000", opinionOn: "2024-03-15",
                    earlierCitation: citation, alternateCitations: true);
                original = bytes;
                proofs.Add($"{key}:responses:{attempt:N}");
                var claim = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync(Kind, token, key));
                var capture = Assert.IsType<HatvpMobilityOpinionEnrichment.Capture>(
                    await reader.ReadArchivedAsync(claim, approval.DocumentSha256, token));
                if (generation == 2)
                {
                    Assert.Null(await reader.AcceptAsync(claim, approval with { PublicLines = [1, 4, 5] }, capture, bytes, token));
                    var checks = 0;
                    Assert.Null(await reader.AcceptAsync(claim, approval, capture, bytes, token, () => ++checks < 3));
                }
                var accepted = Assert.IsType<SnapshotResult>(await reader.AcceptAsync(claim, approval, capture, bytes, token));
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, Kind, accepted.Revision), token);
                Assert.Equal("unchanged", (await reader.FindAdmissionAsync(key, approval, token))?.Outcome);
            }

            async Task Verify(bool first, bool second, System.Data.IDbTransaction? transaction = null)
            {
                var sources = (await db.QueryAsync<(string Kind, string Locator, string[] References)>("""
                    SELECT o.kind, o.locator, o.document_references
                    FROM ingestion.public_observation o
                    JOIN ingestion.batch b ON b.id = o.batch_id
                    JOIN ingestion.source_scope s ON (s.source, s.scope, s.revision) = (b.source, b.publication_scope, b.revision)
                    WHERE b.source = @Kind
                    """, new { Kind }, transaction)).ToDictionary(o => o.Kind);
                Assert.Equal(3, sources.Count);
                Assert.Contains("page 1,", sources["person"].Locator);
                Assert.Equal(second, sources["person"].Locator.Contains("page 4,"));
                Assert.Equal(second, sources["person"].References.Contains(namedReference));
                Assert.Equal(first, sources["organization"].Locator.Contains("page 2,"));
                Assert.Equal(second, sources["organization"].Locator.Contains("page 5,"));
                Assert.Equal(first, sources["position"].Locator.Contains("page 2,"));
                Assert.Equal(second, sources["position"].Locator.Contains("page 5,"));
                Assert.Equal(second, sources["position"].References.Contains(jorfReference));
                Assert.Equal(second, await db.ExecuteScalarAsync<bool>("""
                    SELECT EXISTS (SELECT FROM knowledge.reconciliation_candidate_evidence
                                  WHERE target_kind = 'assignment' AND block_kind = 'cited-assignment')
                    """, transaction: transaction));
                Assert.Equal("Directrice", Assert.Single(await db.QueryAsync<string>("SELECT title FROM read_model.position", transaction: transaction)));
            }

            await Publish(1);
            await Verify(first: true, second: false);
            await Publish(2);
            await Verify(first: true, second: true);
            await using (var tx = await db.BeginTransactionAsync())
            {
                await db.ExecuteAsync("INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Kind, 'document', @proof)",
                    new { Kind, Proof = proofs[0] }, tx);
                await Verify(first: false, second: true, tx);
                await tx.RollbackAsync();
            }
            await Publish(3);
            await Verify(first: true, second: true);
            await new SnapshotStore(dataSource).WithdrawAsync(Kind, "document", proofs[1], token);
            await Verify(first: true, second: false);
            await Publish(4);
            await Verify(first: true, second: false);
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
            Assert.Equal("month", Assert.Single(await db.QueryAsync<string>(
                "SELECT effective_from_precision FROM read_model.graph_edge e WHERE read_model.ordinary_graph_edge_is_public(e)")));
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
