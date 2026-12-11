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
    private const string Exercise = "Mme Zoé Martin a exercé les fonctions de directrice de cabinet au ministère A du 1er janvier 2021 au 30 juin 2024.";
    private const string Project = "L’intéressée envisage de devenir conseillère en mars chez Société B.";
    private const string PageOneHeader = "Édition intégrale\r\nMme Zoé Martin.\r\n";

    private const string Findings = """
        {
          "issue":"findings",
          "coverage":{"pages":[1,2],"reason":null},
          "observations":[
            {"type":"person","id":"p","citations":[{"page":1,"quote":"Mme Zoé Martin.","start_utf8_offset":null}],
             "uncertainty":null,"given_name":"Zoé","family_name":"Martin"},
            {"type":"organization","id":"a","citations":[{"page":1,"quote":"ministère A","start_utf8_offset":null}],
             "uncertainty":null,"name":"ministère A","original_type":null},
            {"type":"organization","id":"b","citations":[{"page":2,"quote":"Société B","start_utf8_offset":null}],
             "uncertainty":null,"name":"Société B","original_type":null},
            {"type":"position","id":"office","citations":[{"page":1,"quote":"__EXERCISE__","start_utf8_offset":null}],
             "uncertainty":null,"person_ref":"p","organization_ref":"a","holder_mention":"Zoé Martin","attribution":"named",
             "title":"directrice de cabinet","normalized_title":"directeur de cabinet","position_kind":"ministerial_cabinet",
             "state":"exercised","exercise_period":"ended",
             "starts_on":{"raw":"1er janvier 2021","value":"2021-01-01","precision":"day"},
             "ends_on":{"raw":"30 juin 2024","value":"2024-06-30","precision":"day"}},
            {"type":"position","id":"project","citations":[{"page":2,"quote":"__PROJECT__","start_utf8_offset":null}],
             "uncertainty":null,"person_ref":"p","organization_ref":"b","holder_mention":"L’intéressée","attribution":"anaphoric",
             "title":"conseillère","normalized_title":null,"position_kind":"professional_affiliation",
             "state":"planned","exercise_period":null,"starts_on":{"raw":"en mars","value":null,"precision":null},"ends_on":null}
          ]
        }
        """;

    [Fact]
    public void Every_observation_variant_declares_its_citation_schema()
    {
        var variants = MobilityDocumentReading.Schema.GetProperty("properties").GetProperty("observations")
            .GetProperty("items").GetProperty("anyOf");

        Assert.All(variants.EnumerateArray(), variant =>
        {
            var citation = variant.GetProperty("properties").GetProperty("citations").GetProperty("items");
            Assert.False(citation.TryGetProperty("$ref", out _));
            Assert.Equal("object", citation.GetProperty("type").GetString());
            Assert.Equal(["page", "quote", "start_utf8_offset"],
                citation.GetProperty("required").EnumerateArray().Select(property => property.GetString()));
        });
    }

    [Fact]
    public void Maps_archived_passages_to_holder_office_and_restricted_project()
    {
        var current = Document();
        var input = MobilityDocumentReading.BuildInput(current);
        var archived = MobilityDocumentReading.ReadInput(current with { Pages = [] }, input);
        var result = MobilityDocumentReading.ReadPersisted(archived, Completed(Reading()), ApprovedPublicPassages());

        Assert.Equal("observations", result.Outcome);
        var snapshot = Assert.IsType<ObservationSnapshot>(result.Snapshot);
        Assert.Equal(HatvpMobilityOpinionConnector.Source, snapshot.Source);
        Assert.Equal(current.Opinion.Evidence.ExternalId, snapshot.PublicationScope);
        Assert.Equal(current.Sha256, snapshot.Document.Sha256);
        Assert.Equal(MobilityDocumentReading.DocumentVersionPrefix + "2025-02-01", snapshot.Document.Version);

        var holder = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        var office = Assert.Single(positions, position => position.TemporalStatus == "ended");
        var project = Assert.Single(positions, position => position.TemporalStatus == "planned");
        Assert.Equal(holder.SourceEntityId, office.PersonKey);
        Assert.Equal(holder.SourceEntityId, project.PersonKey);
        Assert.True(office.Evidence.IsPublic);
        Assert.Contains("directrice\r\nde cabinet", office.Evidence.Locator, StringComparison.Ordinal);
        Assert.Contains($"[{Encoding.UTF8.GetByteCount(PageOneHeader)},", office.Evidence.Locator, StringComparison.Ordinal);
        Assert.Equal(new DateOnly(2024, 6, 30), office.EffectiveTo);
        Assert.False(project.Evidence.IsPublic);
        Assert.Null(project.EffectiveFrom);
        Assert.Equal("en mars", project.EffectiveFromRaw);
        var organizations = snapshot.Observations.OfType<OrganizationObservation>().ToArray();
        Assert.True(Assert.Single(organizations, item => item.SourceEntityId == office.OrganizationKey).Evidence.IsPublic);
        Assert.False(Assert.Single(organizations, item => item.SourceEntityId == project.OrganizationKey).Evidence.IsPublic);
    }

    [Theory]
    [InlineData("\"person_ref\":\"p\"", "\"person_ref\":\"tiers\"", "incomplete", "unresolved_holder")]
    [InlineData("\"state\":\"planned\",\"exercise_period\":null",
        "\"state\":\"planned\",\"exercise_period\":\"current\"", "model_error", "project_claims_exercise")]
    [InlineData("\"holder_mention\":\"Zoé Martin\"", "\"holder_mention\":\"directrice de cabinet\"",
        "model_error", "named_attribution_mismatch")]
    [InlineData("du 1er janvier 2021 au 30 juin 2024.", "du 1er janvier 2021 au 30 juin 2023.",
        "model_error", "citation_not_found_at_anchor")]
    [InlineData("\"ends_on\":null", "\"ends_on\":null,\"is_public\":true",
        "model_error", "invalid_structured_output")]
    [InlineData("\"pages\":[1,2]", "\"pages\":[1]", "incomplete", "missing_page_coverage")]
    public void Rejects_unsupported_or_incomplete_findings(string original, string replacement, string outcome, string reason)
    {
        var result = MobilityDocumentReading.ReadPersisted(Document(),
            Completed(Reading().Replace(original, replacement, StringComparison.Ordinal)), ApprovedPublicPassages());

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void Repeated_quote_requires_matching_byte_offset()
    {
        var document = Document();
        var page = document.Pages[0];
        var repeated = document with { Pages = [page + "\nMme Zoé Martin.", document.Pages[1]] };

        var ambiguous = MobilityDocumentReading.ReadPersisted(repeated, Completed(Reading()), ApprovedPublicPassages());
        Assert.Equal("ambiguous_citation", ambiguous.Reason);
        Assert.Null(ambiguous.Snapshot);

        var chosen = Reading().Replace(
            "\"quote\":\"Mme Zoé Martin.\",\"start_utf8_offset\":null",
            $"\"quote\":\"Mme Zoé Martin.\",\"start_utf8_offset\":{Encoding.UTF8.GetByteCount("Édition intégrale\r\n")}",
            StringComparison.Ordinal);
        Assert.NotNull(MobilityDocumentReading.ReadPersisted(repeated, Completed(chosen), ApprovedPublicPassages()).Snapshot);
    }

    [Fact]
    public void Blocks_public_evidence_that_would_reproduce_a_restricted_project()
    {
        var document = Document();
        var projectPassage = "Mme Zoé Martin. " + Project;
        var input = document with { Pages = [document.Pages[0], projectPassage] };
        var reading = Reading().Replace("\"page\":1,\"quote\":\"Mme Zoé Martin.\"",
                "\"page\":2,\"quote\":\"Mme Zoé Martin.\"", StringComparison.Ordinal)
            .Replace(Project, projectPassage, StringComparison.Ordinal);

        var result = MobilityDocumentReading.ReadPersisted(input, Completed(reading), ApprovedPublicPassages());

        Assert.Equal("public_citation_overlaps_planned_project", result.Reason);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void Blocks_an_exact_public_citation_containing_another_reference_to_the_project()
    {
        var document = Document();
        var input = document with { Pages = [document.Pages[0] + "\n" + Project, document.Pages[1]] };
        var reading = Reading().Replace(Exercise, Exercise + " " + Project, StringComparison.Ordinal);

        var result = MobilityDocumentReading.ReadPersisted(input, Completed(reading), ApprovedPublicPassages());

        Assert.Equal("public_citation_outside_approved_passage", result.Reason);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void Blocks_a_project_misclassified_as_exercised()
    {
        var reading = Reading().Replace("\"state\":\"planned\",\"exercise_period\":null",
            "\"state\":\"exercised\",\"exercise_period\":\"current\"", StringComparison.Ordinal);

        var result = MobilityDocumentReading.ReadPersisted(Document(), Completed(reading), ApprovedPublicPassages());

        Assert.Equal("public_citation_outside_approved_passage", result.Reason);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void Rejects_approved_passage_starting_inside_a_UTF8_character()
    {
        var passage = Assert.Single(ApprovedPublicPassages());
        var result = MobilityDocumentReading.ReadPersisted(Document(), Completed(Reading()),
            [passage with { StartUtf8Offset = 1 }]);

        Assert.Equal("invalid_approved_passages", result.Reason);
        Assert.Null(result.Snapshot);
    }

    [Theory]
    [InlineData("no_findings", "[1,2]", "\"Aucun projet ou exercice attribuable dans les pages lues.\"", "valid_negative")]
    [InlineData("no_findings", "[1,2]", "null", "indeterminate_empty")]
    [InlineData("no_findings", "[1]", "\"Aucun exercice attribuable.\"", "incomplete")]
    [InlineData("unreadable", "[1]", "\"Texte illisible sur la page 2.\"", "unreadable")]
    public void Retains_non_admitted_outcome(string issue, string coverage, string reason, string outcome)
    {
        var result = MobilityDocumentReading.ReadPersisted(Document(),
            Completed($$"""{"issue":"{{issue}}","coverage":{"pages":{{coverage}},"reason":{{reason}}},"observations":[]}"""),
            ApprovedPublicPassages());

        Assert.Equal(outcome, result.Outcome);
        Assert.Null(result.Snapshot);
    }

    [Theory]
    [InlineData("""{"status":"incomplete","output":[]}""", "incomplete")]
    [InlineData("""
        {"status":"completed","output":[{"type":"message","role":"assistant","status":"completed",
        "content":[{"type":"refusal","refusal":"Refus."}]}]}
        """, "provider_refusal")]
    public void Distinguishes_provider_incompleteness_and_refusal(string response, string outcome)
    {
        var result = MobilityDocumentReading.ReadPersisted(Document(), response, ApprovedPublicPassages());
        Assert.Equal(outcome, result.Outcome);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public void Schema_has_closed_required_observation_variants()
    {
        var schema = MobilityDocumentReading.Schema;
        var variants = schema.GetProperty("properties").GetProperty("observations").GetProperty("items").GetProperty("anyOf");

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["person", "organization", "position"], variants.EnumerateArray().Select(variant =>
            variant.GetProperty("properties").GetProperty("type").GetProperty("enum")[0].GetString()));
        Assert.All(variants.EnumerateArray(), variant =>
        {
            Assert.False(variant.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(variant.GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(),
                variant.GetProperty("required").EnumerateArray().Select(property => property.GetString()).Order());
        });
    }

    [Fact]
    public void Responses_request_serializes_nullable_enum_types_as_JSON_Schema_strings()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=demotrack_qualification");
        var pilot = new MobilityReadingPilot(new ConfigurationBuilder().Build(), dataSource);
        var client = new MobilityResponsesClient(services.GetRequiredService<IHttpClientFactory>(), pilot, TimeProvider.System);
        var input = MobilityDocumentReading.BuildInput(Document());
        var request = Assert.IsType<MobilityResponsesRequest>(client.Prepare(input));

        using var body = JsonDocument.Parse(request.Json);
        var format = body.RootElement.GetProperty("text").GetProperty("format");
        var properties = format.GetProperty("schema").GetProperty("properties").GetProperty("observations")
            .GetProperty("items").GetProperty("anyOf")[2].GetProperty("properties");
        var exercisePeriod = properties.GetProperty("exercise_period");
        var precision = properties.GetProperty("starts_on").GetProperty("properties").GetProperty("precision");

        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.All(new[] { exercisePeriod, precision }, field =>
        {
            Assert.Equal(["string", "null"], field.GetProperty("type").EnumerateArray().Select(value => value.GetString()));
            Assert.Contains(field.GetProperty("enum").EnumerateArray(), value => value.ValueKind == JsonValueKind.Null);
        });
    }

    private static MobilityDocumentReadingDocument Document()
    {
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2025/02/deliberation-2025-12.pdf";
        const string number = "2025-12";
        var catalogue = new ObservationDocument(EthicsConnector.Source, "catalogue-v1", "HATVP", "Catalogue",
            EthicsConnector.CatalogueUrl, "mentions HATVP", DateTimeOffset.UnixEpoch, null, new string('b', 64));
        var urlHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        var evidence = new ObservationEvidence($"{EthicsConnector.Source}:{number}:{urlHash}", "Ligne catalogue",
            "official_record", null, [url], Document: catalogue);
        var opinion = new EthicsOpinionObservation(evidence, number, new DateOnly(2025, 2, 1),
            "Reconversion professionnelle (resp.)", null, url, "zoe martin");
        return new(opinion, new string('a', 64), DateTimeOffset.UnixEpoch,
            [PageOneHeader + Exercise.Replace("directrice de", "directrice\r\nde", StringComparison.Ordinal), Project]);
    }

    private static string Reading() => Findings.Replace("__EXERCISE__", Exercise, StringComparison.Ordinal)
        .Replace("__PROJECT__", Project, StringComparison.Ordinal);

    private static MobilityPublicPassage[] ApprovedPublicPassages() =>
        [new(1, 0, Encoding.UTF8.GetByteCount(Document().Pages[0]))];

    private static string Completed(string output) => JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[]
        {
            new { type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = output } } }
        }
    });
}
