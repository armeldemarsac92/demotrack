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
        const string number = "2025-12";
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2025/02/deliberation-2025-12.pdf";
        var evidence = new ObservationEvidence(number, "Ligne catalogue", "official_record", null, [url]);
        var opinion = new EthicsOpinionObservation(evidence, number, new DateOnly(2025, 2, 1),
            "Reconversion professionnelle (resp.)", null, url);
        return new(opinion, new string('a', 64), ["Page 1", "Page 2"]);
    }
}
