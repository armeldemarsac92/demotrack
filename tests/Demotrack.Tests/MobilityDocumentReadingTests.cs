using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class MobilityDocumentReadingTests
{
    [Fact]
    public void Every_observation_variant_uses_single_line_citations_and_only_positions_name_supported_fields()
    {
        var variants = MobilityDocumentReading.BuildSchema([new("research_leadership", "Direction scientifique")])
            .GetProperty("properties").GetProperty("observations").GetProperty("items").GetProperty("anyOf");

        Assert.All(variants.EnumerateArray(), variant =>
        {
            var properties = variant.GetProperty("properties");
            var position = properties.GetProperty("type").GetProperty("enum")[0].GetString() == "position";
            var citation = properties.GetProperty("citations").GetProperty("items");
            Assert.False(citation.TryGetProperty("$ref", out _));
            Assert.False(citation.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal("object", citation.GetProperty("type").GetString());
            string[] fields = position ? ["line_id", "supports"] : ["line_id"];
            Assert.Equal(fields, citation.GetProperty("required").EnumerateArray().Select(property => property.GetString()));
            var citationProperties = citation.GetProperty("properties");
            Assert.Equal(fields, citationProperties.EnumerateObject().Select(property => property.Name));
            Assert.Equal("integer", citationProperties.GetProperty("line_id").GetProperty("type").GetString());
            if (position)
            {
                var supports = citationProperties.GetProperty("supports");
                Assert.Equal("array", supports.GetProperty("type").GetString());
                Assert.Equal(["holder", "role", "organization", "modality", "start", "end", "classification"],
                    supports.GetProperty("items").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
            }
        });
    }

    [Fact]
    public void Schema_has_closed_required_observation_variants()
    {
        var schema = MobilityDocumentReading.BuildSchema([new("research_leadership", "Direction scientifique")]);
        var variants = schema.GetProperty("properties").GetProperty("observations").GetProperty("items").GetProperty("anyOf");

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["person", "organization", "position"], variants.EnumerateArray().Select(variant =>
            variant.GetProperty("properties").GetProperty("type").GetProperty("enum")[0].GetString()));
        Assert.All(variants.EnumerateArray(), variant =>
        {
            Assert.False(variant.GetProperty("additionalProperties").GetBoolean());
            var properties = variant.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray();
            Assert.Equal("type", properties[0]);
            Assert.Equal(properties.Order(),
                variant.GetProperty("required").EnumerateArray().Select(property => property.GetString()).Order());
        });
    }

    [Fact]
    public void Schema_with_an_empty_catalogue_only_allows_a_proposed_position_kind()
    {
        var variants = MobilityDocumentReading.BuildSchema([]).GetProperty("properties").GetProperty("observations")
            .GetProperty("items").GetProperty("anyOf");

        var position = Assert.Single(variants.EnumerateArray().Select(variant => variant.GetProperty("properties")),
            properties => properties.GetProperty("type").GetProperty("enum")[0].GetString() == "position");
        var classification = position.GetProperty("classification");
        Assert.False(classification.TryGetProperty("anyOf", out _));
        Assert.Equal("string", ClassificationField(classification, "label").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("ministerial_office", "Membre du Gouvernement")]
    [InlineData("research_leadership", "Direction scientifique")]
    public void Responses_request_uses_the_supplied_position_types(string code, string label)
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().Build(), dataSource);
        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var input = MobilityDocumentReading.BuildInput(Document(), [new(1, 0, 6)], [])!;
        var request = Assert.IsType<OpenAiRequest>(client.Prepare(input, [new(code, label)]));

        using var body = JsonDocument.Parse(request.Json);
        var format = body.RootElement.GetProperty("text").GetProperty("format");
        var position = format.GetProperty("schema").GetProperty("properties").GetProperty("observations")
            .GetProperty("items").GetProperty("anyOf")[2].GetProperty("properties");
        var exercisePeriod = position.GetProperty("exercise_period");
        var precision = position.GetProperty("starts_on").GetProperty("properties").GetProperty("precision");
        var choices = position.GetProperty("classification").GetProperty("anyOf");
        Assert.Equal(2, choices.GetArrayLength());
        var knownKind = ClassificationField(choices[0], "code");
        var proposedKind = ClassificationField(choices[1], "label");

        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.All(new[] { exercisePeriod, precision }, field =>
        {
            Assert.Equal(["string", "null"], field.GetProperty("type").EnumerateArray().Select(value => value.GetString()));
            Assert.Contains(field.GetProperty("enum").EnumerateArray(), value => value.ValueKind == JsonValueKind.Null);
        });
        Assert.False(position.TryGetProperty("position_kind", out _));
        Assert.False(position.TryGetProperty("proposed_position_kind", out _));
        Assert.Equal("string", knownKind.GetProperty("type").GetString());
        Assert.Equal([code], knownKind.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));

        Assert.Equal("string", proposedKind.GetProperty("type").GetString());
        Assert.Equal(1, proposedKind.GetProperty("minLength").GetInt32());
        Assert.False(proposedKind.TryGetProperty("enum", out _));

        using var baseInput = JsonDocument.Parse(input);
        using var providerInput = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
        Assert.All(baseInput.RootElement.EnumerateObject().Where(field => field.Name != "excerpts"), field =>
            Assert.True(JsonElement.DeepEquals(field.Value, providerInput.RootElement.GetProperty(field.Name))));
        Assert.False(baseInput.RootElement.TryGetProperty("position_types", out _));
        var option = Assert.Single(providerInput.RootElement.GetProperty("position_types").EnumerateArray());
        Assert.Equal(code, option.GetProperty("code").GetString());
        Assert.Equal(label, option.GetProperty("label").GetString());
    }

    [Fact]
    public void Approved_full_transfer_uses_the_same_numbered_wire_and_keeps_its_approval()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var document = Document();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(ApprovalSettings(document)).Build();
        var pilot = new MobilityReadingPilot(configuration, dataSource);
        var transfer = Assert.IsType<MobilityAuthorizedTransfer>(pilot.Authorize(document));
        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var request = Assert.IsType<OpenAiRequest>(client.Prepare(transfer.ExcerptInput, []));
        using var body = JsonDocument.Parse(request.Json);
        using var providerInput = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);

        Assert.Equal("""{"Reference":"review-1","HolderName":"Camille Exemple","PublicPassages":[{"Page":1,"StartUtf8Offset":0,"EndUtf8Offset":6}]}""",
            JsonSerializer.Serialize(transfer.Approval));
        Assert.Equal("""{"producer":"HATVP","opinion_number":"2025-12","opinion_on":"2025-02-01","category":"Reconversion professionnelle (resp.)","pages":[{"page":1,"text":"Page 1"},{"page":2,"text":"Page 2"}]}""",
            MobilityDocumentReading.BuildInput(document));
        Assert.False(providerInput.RootElement.TryGetProperty("pages", out _));
        var lines = providerInput.RootElement.GetProperty("excerpts").EnumerateArray().Select(
            excerpt => Assert.Single(excerpt.GetProperty("lines").EnumerateArray()));
        Assert.Equal([1, 2], lines.Select(line => line.GetProperty("id").GetInt32()));
        Assert.Equal(document.Pages, lines.Select(line => line.GetProperty("text").GetString()));

        Assert.Equal("hatvp-mobility-observations-v4-excerpt-p11-fields-sol", MobilityDocumentReading.ContractVersion);
        Assert.Equal("11", MobilityDocumentReading.InstructionVersion);
        Assert.Equal("9", MobilityDocumentReading.SchemaVersion);
        Assert.Equal("responses:2:3:", MobilityDocumentReading.DocumentVersionPrefix);
        Assert.Equal(MobilityDocumentReading.Instructions, body.RootElement.GetProperty("instructions").GetString());
        Assert.Equal("gpt-6.2-sol", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("high", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal(8000, body.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.False(body.RootElement.GetProperty("store").GetBoolean());
    }

    [Theory]
    [InlineData("Global", "sol-standard-2026-12-12")]
    [InlineData("Europe", "sol-standard-eu-2026-12-12")]
    public void Responses_reserves_and_accounts_for_sol_usage_at_the_regional_price(string region, string version)
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var document = Document();
        var settings = ApprovalSettings(document);
        settings["Canonical:MobilityReadingPilot:Region"] = region;
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), dataSource);
        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var input = MobilityDocumentReading.BuildInput(document, [new(1, 0, 6)], [])!;
        var request = Assert.IsType<OpenAiRequest>(client.Prepare(input, []));
        using var usage = JsonDocument.Parse("""
            {"input_tokens":1000,"input_tokens_details":{"cached_tokens":600,"cache_write_tokens":300},"output_tokens":500}
            """);
        var multiplier = region == "Europe" ? 1.10m : 1m;
        Assert.Equal(version, request.PricingVersion);
        Assert.Equal(multiplier * (0.08m + (Encoding.UTF8.GetByteCount(request.Json) + 8192) * 0.0000025m),
            request.MaximumCostUsd);
        Assert.Equal(multiplier * 0.00601m, client.Cost(usage.RootElement));
    }

    [Theory]
    [InlineData("Global", "terra-standard-2026-12-12")]
    [InlineData("Europe", "terra-standard-eu-2026-12-12")]
    public void Document_responses_selects_terra_at_the_regional_price(string region, string version)
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var settings = ApprovalSettings(Document());
        settings["Canonical:MobilityReadingPilot:Region"] = region;
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), dataSource);
        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var schema = MobilityDocumentReading.BuildSchema([]);
        var sol = Assert.IsType<OpenAiRequest>(client.PrepareDocument("Read the excerpt", "Excerpt", "positions", schema,
            "Test document", "Test excerpt"));
        var terra = Assert.IsType<OpenAiRequest>(client.PrepareDocument("Read the excerpt", "Excerpt", "positions", schema,
            "Test document", "Test excerpt", model: MobilityResponsesClient.TerraModel));
        using var usage = JsonDocument.Parse("""
            {"input_tokens":1000,"input_tokens_details":{"cached_tokens":600,"cache_write_tokens":300},"output_tokens":500}
            """);
        var multiplier = region == "Europe" ? 1.10m : 1m;

        Assert.Equal(sol.Json.Replace("\"gpt-6.2-sol\"", "\"gpt-6.1-terra\"", StringComparison.Ordinal), terra.Json);
        Assert.Equal(version, terra.PricingVersion);
        Assert.Equal(multiplier * (0.04m + (Encoding.UTF8.GetByteCount(terra.Json) + 8192) * 0.00000125m),
            terra.MaximumCostUsd);
        Assert.Equal(multiplier * 0.003005m, client.Cost(usage.RootElement, MobilityResponsesClient.TerraModel));
    }

    [Fact]
    public void Excerpt_transfer_numbers_only_approved_lines_and_keeps_the_approval_and_reuse_identity()
    {
        const string expectedInput = """
            {"producer":"HATVP","opinion_number":"2025-12","opinion_on":"2025-02-01","category":"Reconversion professionnelle (resp.)","excerpts":[{"page":1,"start_utf8_offset":4,"text":"\u00C0vis\r\nr\u00F4le\n\n\u00E9"},{"page":1,"start_utf8_offset":30,"text":"Suite\r\u00E9."},{"page":3,"start_utf8_offset":0,"text":"Projet"}]}
            """;
        const string expectedExcerpts = """
            [
              {"page":1,"lines":[{"id":1,"start_utf8_offset":4,"text":"Àvis\r\n"},{"id":2,"start_utf8_offset":11,"text":"rôle\n"},
                                 {"id":3,"start_utf8_offset":17,"text":"\n"},{"id":4,"start_utf8_offset":18,"text":"é"}]},
              {"page":1,"lines":[{"id":5,"start_utf8_offset":30,"text":"Suite\r"},{"id":6,"start_utf8_offset":36,"text":"é."}]},
              {"page":3,"lines":[{"id":7,"start_utf8_offset":0,"text":"Projet"}]}
            ]
            """;
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var document = Document() with { Pages = ["gap Àvis\r\nrôle\n\né [privé] Suite\ré.", "", "Projet et remarque privée."] };
        var settings = ApprovalSettings(document);
        AddExcerptSettings(settings, expectedInput);
        AddPassage(settings, "TransferPassages:1", page: 1, start: 30, end: 39);
        AddPassage(settings, "TransferPassages:2", page: 1, start: 4, end: 20);
        AddPassage(settings, "PublicPassages:0", page: 1, start: 30, end: 39);
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), dataSource);
        var transfer = Assert.IsType<MobilityAuthorizedTransfer>(pilot.Authorize(document));
        Assert.Equal(expectedInput, transfer.ExcerptInput);

        const string qualifiedContract = "hatvp-mobility-observations-v4-excerpt-p11-fields-sol";
        var qualifiedIdentity = JsonSerializer.Serialize(new
        {
            contract = qualifiedContract, approval = transfer.Approval, input = expectedInput, pilot.ProjectId, pilot.Region
        });
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(qualifiedIdentity))),
            MobilityReadingPilotRun.ReuseKey(MobilityDocumentReading.ContractVersion, transfer.Approval,
                transfer.ExcerptInput, pilot.ProjectId, pilot.Region));

        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var request = Assert.IsType<OpenAiRequest>(client.Prepare(transfer.ExcerptInput, []));
        using var body = JsonDocument.Parse(request.Json);
        using var providerInput = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
        Assert.Equal(MobilityDocumentReading.Instructions, body.RootElement.GetProperty("instructions").GetString());
        Assert.Equal("Haute Autorité pour la transparence de la vie publique",
            body.RootElement.GetProperty("metadata").GetProperty("source").GetString());
        Assert.Equal(["producer", "opinion_number", "opinion_on", "category", "excerpts", "position_types"],
            providerInput.RootElement.EnumerateObject().Select(field => field.Name));
        using var numbered = JsonDocument.Parse(expectedExcerpts);
        Assert.True(JsonElement.DeepEquals(numbered.RootElement, providerInput.RootElement.GetProperty("excerpts")));
        Assert.True(JsonElement.DeepEquals(MobilityDocumentReading.BuildSchema([]),
            body.RootElement.GetProperty("text").GetProperty("format").GetProperty("schema")));
    }

    [Fact]
    public void Numbered_citations_use_archived_bytes_and_leave_invalid_spans_visible_in_the_restricted_proposal()
    {
        const string input = """
            {"excerpts":[{"page":2,"lines":[{"id":1,"start_utf8_offset":20,"text":"Àvis\r\n"},
                                            {"id":2,"start_utf8_offset":27,"text":"rôle\n"},
                                            {"id":3,"start_utf8_offset":33,"text":"fin"}]},
                         {"page":2,"lines":[{"id":4,"start_utf8_offset":60,"text":"Suite"}]},
                         {"page":4,"lines":[{"id":5,"start_utf8_offset":4,"text":"Projet"}]}]}
            """;
        const string output = """
            {"issue":"findings","coverage":{"pages":[2,4],"reason":null},"observations":[
                {"type":"person","id":"p","uncertainty":null,"given_name":"Camille","family_name":"Exemple",
                 "citations":[{"first_line_id":1,"last_line_id":2},
                              {"first_line_id":5,"last_line_id":5},
                              {"line_id":3},
                              {"first_line_id":3,"last_line_id":4},
                              {"first_line_id":4,"last_line_id":5},
                              {"first_line_id":2,"last_line_id":1},
                              {"first_line_id":0,"last_line_id":1},
                              {"first_line_id":5,"last_line_id":999},
                              {"first_line_id":5,"last_line_id":999999999999}]},
                {"type":"position","id":"r","person_ref":"p","organization_ref":null,
                 "holder_mention":"l'intéressée","attribution":"anaphoric","title":"rôle","normalized_title":null,
                 "state":"exercised","exercise_period":null,"starts_on":null,"ends_on":null,
                 "classification":{"label":"Direction"},"uncertainty":null,
                 "citations":[{"line_id":2,"supports":["role","classification"]}]}]}
            """;
        var document = Document() with { Pages = ["", "Texte récupéré depuis une autre version.", "", ""] };
        var proposal = Assert.IsType<ObservationSnapshot>(MobilityDocumentReading.BuildProposal(document,
            CompletedResponse(output), Guid.NewGuid(), JsonSerializer.Serialize(new { input })));
        var evidence = Assert.Single(proposal.Observations.OfType<PersonObservation>()).Evidence;

        Assert.False(evidence.IsPublic);
        Assert.Equal("Citation localisée, page 2, octets UTF-8 [20, 33) — Àvis\r\nrôle\n\n" + """
            Citation localisée, page 4, octets UTF-8 [4, 10) — Projet
            Citation localisée, page 2, octets UTF-8 [33, 36) — fin
            Citation non résolue, lignes proposées [3, 4]
            Citation non résolue, lignes proposées [4, 5]
            Citation non résolue, lignes proposées [2, 1]
            Citation non résolue, lignes proposées [0, 1]
            Citation non résolue, lignes proposées [5, 999]
            Citation non résolue, identifiants de ligne invalides
            """, evidence.Locator);
        var position = Assert.Single(proposal.Observations.OfType<PositionObservation>());
        Assert.False(position.Evidence.IsPublic);
        Assert.Equal("Citation localisée, page 2, octets UTF-8 [27, 33) — rôle\n", position.Evidence.Locator);
    }

    [Theory]
    [InlineData("TransferMode", "unknown")]
    [InlineData("TransferMode", null)]
    [InlineData("TransferSha256", null)]
    [InlineData("TransferSha256", "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    [InlineData("ApprovedSha256", null)]
    [InlineData("TransferAuthorization", null)]
    [InlineData("TransferPassages:0:StartUtf8Offset", null)]
    [InlineData("TransferPassages:0:Page", "4")]
    [InlineData("PublicPassages:0:Page", "1")]
    public void Invalid_excerpt_authorization_does_not_fall_back_to_full_transfer(string field, string? value)
    {
        const string expectedInput = """
            {"producer":"HATVP","opinion_number":"2025-12","opinion_on":"2025-02-01","category":"Reconversion professionnelle (resp.)","excerpts":[{"page":3,"start_utf8_offset":0,"text":"Projet"}]}
            """;
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var document = Document() with { Pages = ["Page 1", "", "Projet et suite."] };
        var settings = ApprovalSettings(document);
        AddExcerptSettings(settings, expectedInput);
        AddPassage(settings, "PublicPassages:0", page: 3, start: 0, end: 6);
        settings["Canonical:MobilityReadingPilot:" + field] = value;
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), dataSource);

        Assert.Null(pilot.Authorize(document));
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"TransferMode":"Full"}""", true)]
    [InlineData("""{"transfermode":{"value":"Excerpt"}}""", false)]
    [InlineData("""{"TransferMode":null}""", false)]
    [InlineData("""{"TransferPassages":{}}""", false)]
    [InlineData("""{"TransferPassages":[]}""", false)]
    [InlineData("""{"TransferMode":"Full","TransferSha256":null}""", false)]
    public void Full_transfer_requires_excerpt_settings_to_be_absent_in_json(string json, bool authorized)
    {
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var document = Document();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            {"Canonical":{"MobilityReadingPilot":
            """ + json + "}}"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(ApprovalSettings(document)).AddJsonStream(stream).Build();
        var pilot = new MobilityReadingPilot(configuration, dataSource);

        var transfer = pilot.Authorize(document);
        Assert.Equal(authorized, transfer is not null);
        if (authorized)
            Assert.NotNull(transfer?.ExcerptInput);
    }

    [Fact]
    public void Publication_requires_coverage_on_the_cited_page_and_retains_explicit_references()
    {
        const string page1 = "Camille Exemple. Vu : l'avis n° 2024-A-45 du 1er août 2024 relatif à la mobilité professionnelle de Madame Camille Exemple ;";
        const string page2 = "Directrice (JORFTEXT012345678901)";
        var document = Document() with { Pages = [page1, page2] };
        MobilityPublicPassage[] transfer =
            [new(1, 0, Encoding.UTF8.GetByteCount(page1)), new(2, 0, Encoding.UTF8.GetByteCount(page2))];
        var input = MobilityDocumentReading.BuildInput(document, transfer, [transfer[0]])!;
        var wire = JsonSerializer.Serialize(new { input = MobilityDocumentReading.BuildProviderInput(input, []) });
        var response = CompletedResponse("""
            {"issue":"findings","coverage":{"pages":[1,2],"reason":null},"observations":[
              {"type":"person","id":"p","given_name":"Camille","family_name":"Exemple",
               "citations":[{"line_id":1}],"uncertainty":null},
              {"type":"position","id":"r","person_ref":"p","organization_ref":null,"holder_mention":"Camille Exemple",
               "attribution":"named","title":"Directrice","normalized_title":null,
               "classification":{"code":"administrative_assignment"},"state":"exercised","exercise_period":"ended",
               "starts_on":null,"ends_on":null,"citations":[{"line_id":2,"supports":["role"]}],"uncertainty":null}
            ]}
            """);
        var attempt = Guid.NewGuid();

        Assert.Null(MobilityDocumentReading.BuildPublication(document, response, attempt, wire,
            new("test", "Camille Exemple", [transfer[0]])));
        var published = Assert.IsType<ObservationSnapshot>(MobilityDocumentReading.BuildPublication(document, response,
            attempt, wire, new("test", "Camille Exemple", [transfer[1], transfer[0]])));
        Assert.Equal("hatvp-mobility-opinion:2024-45:2024-08-01",
            Assert.Single(Assert.Single(published.Observations.OfType<PersonObservation>()).Evidence.References));
        Assert.Equal("https://www.legifrance.gouv.fr/jorf/id/JORFTEXT012345678901",
            Assert.Single(Assert.Single(published.Observations.OfType<PositionObservation>()).Evidence.References));
    }

    [Fact]
    public void Excerpt_ranges_require_whole_utf8_characters_and_continuous_public_coverage()
    {
        var document = Document() with { Pages = ["Ééxéy"] };
        Assert.NotNull(MobilityDocumentReading.BuildInput(document, [new(1, 0, 2), new(1, 2, 4)], [new(1, 0, 4)]));
        Assert.Null(MobilityDocumentReading.BuildInput(document, [new(1, 1, 4)], []));
        Assert.Null(MobilityDocumentReading.BuildInput(document, [new(1, 0, 3)], []));
        Assert.Null(MobilityDocumentReading.BuildInput(document, [new(1, 0, 4), new(1, 2, 5)], []));
        Assert.Null(MobilityDocumentReading.BuildInput(document, [new(1, 0, 4), new(1, 5, 7)], [new(1, 0, 7)]));
        Assert.Null(MobilityDocumentReading.BuildInput(document, [new(1, 0, 8), new(1, 7, 9)], []));
    }

    [Theory]
    [InlineData(""" "position_kind": "professional_affiliation" """)]
    [InlineData(""" "classification": {"code": "professional_affiliation"} """)]
    public void Completed_response_keeps_uncertain_observations_as_restricted_linked_proposals(string classification)
    {
        var document = Document();
        var attempt = Guid.Parse("5ee11812-e747-487d-b803-3d4c3b66b015");
        var output = $$"""
            {
              "issue": "findings",
              "coverage": {"pages": [1, 2], "reason": null},
              "observations": [
                {"type": "person", "id": "p", "citations": [{"page": 1, "quote": "Camille Exemple", "start_utf8_offset": null}],
                 "uncertainty": null, "given_name": "Camille", "family_name": "Exemple"},
                {"type": "organization", "id": "o", "citations": [], "uncertainty": null,
                 "name": "Bureau Exemple", "original_type": "association"},
                {"type": "position", "id": "r", "person_ref": "p", "organization_ref": "o", "holder_mention": "l'intéressée",
                 "attribution": "anaphoric", "title": "responsable de projet", "normalized_title": null,
                 {{classification}}, "state": "planned", "exercise_period": null,
                 "starts_on": {"raw": "en février 2025", "value": "2025-02-01", "precision": "month"}, "ends_on": null,
                 "citations": [{"page": 99, "quote": "Passage absent du\u0000 PDF", "start_utf8_offset": 140}],
                 "uncertainty": "Attribution incertaine"}
              ]
            }
            """;
        var snapshot = Assert.IsType<ObservationSnapshot>(
            MobilityDocumentReading.BuildProposal(document, CompletedResponse(output), attempt));
        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        var requestKey = document.Opinion.Evidence.ExternalId;
        var legacyDocumentKey = $"{HatvpMobilityOpinionObservations.Source}:{requestKey}";
        Assert.Equal(MobilityDocumentReading.ProposalScope(requestKey, attempt), snapshot.PublicationScope);
        Assert.NotEqual(snapshot.PublicationScope, snapshot.Document.ExternalId);
        Assert.Equal("responses:2:3:2025-02-01", snapshot.Document.Version);
        Assert.Equal(document.CollectedAt, snapshot.Document.CollectedAt);
        Assert.Equal(document.Sha256, snapshot.Document.Sha256);
        Assert.NotNull(snapshot.DocumentWithdrawalAliases);
        Assert.Equal([document.Opinion.ReferenceUrl, legacyDocumentKey, requestKey], snapshot.DocumentWithdrawalAliases);
        Assert.All(snapshot.Observations, item =>
        {
            Assert.False(item.Evidence.IsPublic);
            Assert.Equal("assertion", item.Evidence.AssertionKind);
            Assert.StartsWith(legacyDocumentKey + ":responses:", item.Evidence.ExternalId);
            Assert.Contains(new ObservationWithdrawalKey("observation", legacyDocumentKey + ":subject"), item.Evidence.WithdrawalKeys!);
        });
        Assert.Equal(person.SourceEntityId, position.PersonKey);
        Assert.Equal(organization.SourceEntityId, position.OrganizationKey);
        Assert.Equal("association", organization.OriginalType);
        Assert.Equal("responsable de projet", position.Title);
        Assert.Equal("planned", position.TemporalStatus);
        Assert.Equal("professional_affiliation", position.PositionKind);
        Assert.Null(position.PositionTypeLabel);
        Assert.Equal(new DateOnly(2025, 2, 1), position.EffectiveFrom);
        Assert.Equal("month", position.EffectiveFromPrecision);
        Assert.Equal("en février 2025", position.EffectiveFromRaw);
        Assert.Equal("""Citation proposée, page 99, décalage UTF-8 proposé 140 — Passage absent du\u0000 PDF""", position.Evidence.Locator);
    }

    [Theory]
    [InlineData(true, 27, 32, 35, 44)]
    [InlineData(false, 7, 12, 15, 24)]
    public void Quotes_are_located_by_unique_match_or_exact_offset_on_the_claimed_page_in_the_archived_request(
        bool excerpt, int start, int end, int repeatedStart, int repeatedEnd)
    {
        var input = excerpt
            ? """
              {"excerpts":[{"page":1,"start_utf8_offset":20,"text":"Àvis: rôle ; répété"},
                           {"page":1,"start_utf8_offset":60,"text":"répété"},
                           {"page":2,"start_utf8_offset":0,"text":"rôle et hors transfert"}]}
              """
            : """
              {"pages":[{"page":1,"text":"Àvis: rôle ; répété ; répété"},
                        {"page":2,"text":"rôle et hors transfert"}]}
              """;
        var requestJson = JsonSerializer.Serialize(new { input });
        var output = FormattableString.Invariant($$"""
            {
              "issue": "findings",
              "coverage": {"pages": [1, 2], "reason": null},
              "observations": [
                {"type": "person", "id": "p", "uncertainty": null, "given_name": "Camille", "family_name": "Exemple",
                 "citations": [{"page": 1, "quote": "rôle", "start_utf8_offset": 1},
                               {"page": 1, "quote": "répété", "start_utf8_offset": {{repeatedStart}}},
                               {"page": 1, "quote": "répété", "start_utf8_offset": {{repeatedStart + 2}}},
                               {"page": 1, "quote": "répété", "start_utf8_offset": null},
                               {"page": 1, "quote": "hors transfert", "start_utf8_offset": 0}]}
              ]
            }
            """);
        var document = Document() with { Pages = ["hors transfert", "Page 2"] };

        var proposal = Assert.IsType<ObservationSnapshot>(
            MobilityDocumentReading.BuildProposal(document, CompletedResponse(output), Guid.NewGuid(), requestJson));
        var evidence = Assert.Single(proposal.Observations).Evidence;
        Assert.False(evidence.IsPublic);
        Assert.Equal(FormattableString.Invariant($"""
            Citation localisée, page 1, octets UTF-8 [{start}, {end}) — rôle
            Citation localisée, page 1, octets UTF-8 [{repeatedStart}, {repeatedEnd}) — répété
            Citation proposée, page 1, décalage UTF-8 proposé {repeatedStart + 2} — répété
            Citation proposée, page 1 — répété
            Citation proposée, page 1, décalage UTF-8 proposé 0 — hors transfert
            """), evidence.Locator);
    }

    [Theory]
    [InlineData(""" "position_kind": null, "proposed_position_kind": "Direction scientifique" """, "Direction scientifique")]
    [InlineData(""" "classification": {"label": "Direction scientifique"} """, "Direction scientifique")]
    [InlineData(""" "classification": {"code": "scientific_direction"} """, "Direction scientifique", "scientific_direction")]
    [InlineData(""" "position_kind": null, "proposed_position_kind": null """, null)]
    [InlineData(""" "classification": {"label": "---"} """, null)]
    public void A_position_uses_an_archived_type_or_a_proposed_label(string classification, string? expectedLabel,
        string expectedCode = "")
    {
        var output = $$"""
            {
              "issue": "findings",
              "coverage": {"pages": [1, 2], "reason": null},
              "observations": [
                {"type": "person", "id": "p", "citations": [], "uncertainty": null,
                 "given_name": "Camille", "family_name": "Exemple"},
                { {{classification}}, "type": "position", "id": "r", "person_ref": "p", "organization_ref": null,
                 "holder_mention": "l'intéressée", "attribution": "anaphoric", "title": "directrice scientifique",
                 "normalized_title": null,
                 "state": "exercised", "exercise_period": "current", "starts_on": null, "ends_on": null,
                 "citations": [], "uncertainty": "Intitulé à confirmer"}
              ]
            }
            """;

        var document = Document();
        const string input = """
            {"pages":[{"page":1,"text":"Page 1"},{"page":2,"text":"Page 2"}],
             "position_types":[{"code":"scientific_direction","label":"Direction scientifique"}]}
            """;
        var request = JsonSerializer.Serialize(new { input });
        var snapshot = Assert.IsType<ObservationSnapshot>(
            MobilityDocumentReading.BuildProposal(document, CompletedResponse(output), Guid.NewGuid(), request));
        if (expectedLabel is null)
        {
            Assert.Empty(snapshot.Observations.OfType<PositionObservation>());
            return;
        }
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal(expectedCode, position.PositionKind);
        Assert.Equal(expectedLabel, position.PositionTypeLabel);
        Assert.False(position.Evidence.IsPublic);
    }

    private static JsonElement ClassificationField(JsonElement choice, string field)
    {
        Assert.Equal("object", choice.GetProperty("type").GetString());
        Assert.False(choice.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(field, Assert.Single(choice.GetProperty("required").EnumerateArray()).GetString());
        var property = Assert.Single(choice.GetProperty("properties").EnumerateObject());
        Assert.Equal(field, property.Name);
        return property.Value;
    }

    [Fact]
    public void Observation_without_type_leaves_the_response_unmapped()
    {
        const string output = """{"issue":"findings","coverage":{"pages":[1,2],"reason":null},"observations":[{}]}""";

        Assert.Null(MobilityDocumentReading.BuildProposal(Document(), CompletedResponse(output), Guid.NewGuid()));
    }

    private static string CompletedResponse(string output) => JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[]
        {
            new
            {
                type = "message", status = "completed", role = "assistant",
                content = new[] { new { type = "output_text", text = output } }
            }
        }
    });

    private static Dictionary<string, string?> ApprovalSettings(MobilityDocumentReadingDocument document)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Canonical:MobilityReadingPilot:Database"] = "demotrack_qualification",
            ["Canonical:MobilityReadingPilot:RequestKey"] = document.Opinion.Evidence.ExternalId,
            ["Canonical:MobilityReadingPilot:ApprovedSha256"] = document.Sha256,
            ["Canonical:MobilityReadingPilot:TransferAuthorization"] = "review-1",
            ["Canonical:MobilityReadingPilot:HolderName"] = "Camille Exemple",
            ["Canonical:MobilityReadingPilot:ProjectId"] = "proj_test",
            ["Canonical:MobilityReadingPilot:Region"] = "Global"
        };
        AddPassage(settings, "PublicPassages:0", page: 1, start: 0, end: 6);
        return settings;
    }

    private static void AddExcerptSettings(Dictionary<string, string?> settings, string input)
    {
        settings["Canonical:MobilityReadingPilot:TransferMode"] = "Excerpt";
        settings["Canonical:MobilityReadingPilot:TransferSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        AddPassage(settings, "TransferPassages:0", page: 3, start: 0, end: 6);
    }

    private static void AddPassage(Dictionary<string, string?> settings, string field, int page, int start, int end)
    {
        var key = "Canonical:MobilityReadingPilot:" + field;
        settings[key + ":Page"] = FormattableString.Invariant($"{page}");
        settings[key + ":StartUtf8Offset"] = FormattableString.Invariant($"{start}");
        settings[key + ":EndUtf8Offset"] = FormattableString.Invariant($"{end}");
    }

    private static MobilityDocumentReadingDocument Document()
    {
        const string number = "2025-12";
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2025/02/deliberation-2025-12.pdf";
        var collectedAt = new DateTimeOffset(2025, 2, 2, 14, 15, 0, TimeSpan.Zero);
        var catalogue = new ObservationDocument("ethics:catalogue", "rules", "HATVP", "Catalogue",
            EthicsConnector.CatalogueUrl, EthicsConnector.TermsUrl, collectedAt.AddDays(-1), PublishedOn: null, new string('b', 64));
        var evidence = new ObservationEvidence(number, "Ligne catalogue", "official_record", null, [url], Document: catalogue);
        var opinion = new EthicsOpinionObservation(evidence, number, new DateOnly(2025, 2, 1),
            "Reconversion professionnelle (resp.)", null, url);
        return new(opinion, new string('a', 64), ["Page 1", "Page 2"], collectedAt);
    }
}
