using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal static class BodaccNotices
{
    private const string Records = "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records";
    private const string EntityFields = "id,dateparution,registre,listepersonnes";
    private const string ModificationFields = ",familleavis,modificationsgenerales";
    private const int MaxResponseBytes = 32 * 1024;
    private static readonly JsonSerializerOptions SourceJson = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    public static async Task<BodaccNotice[]?> ReadAsync(HttpClient client, string firstId, string secondId,
        CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.resolve");
        activity?.SetTag("source", "bodacc");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var url = new Uri(RecordsUrl($"id in ('{firstId}','{secondId}')", EntityFields + ModificationFields + ",typeavis"));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "application/json")
            return null;

        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var page = JsonSerializer.Deserialize<BodaccNoticePage>(payload, SourceJson);
        return page is { TotalCount: 2, Results.Length: 2 } &&
            page.Results.Count(result => result?.Id == firstId) == 1 &&
            page.Results.Count(result => result?.Id == secondId) == 1 ? page.Results : null;
    }

    public static T? ReadEmbedded<T>(string? value) =>
        value is null ? default : JsonSerializer.Deserialize<T>(value, SourceJson);

    public static Dictionary<string, string?>? ReadOffice(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value.Deserialize<Dictionary<string, string?>>(SourceJson) : null;

    public static string EvidenceUrl(string id, bool includesModification) =>
        RecordsUrl($"id = '{id}'", includesModification ? EntityFields + ModificationFields : EntityFields);

    private static string RecordsUrl(string filter, string fields) =>
        $"{Records}?where={Uri.EscapeDataString(filter)}&select={fields}&limit=2";

    private sealed record BodaccNoticePage(
        [property: JsonPropertyName("total_count")] int TotalCount,
        [property: JsonPropertyName("results")] BodaccNotice[]? Results);
}

internal sealed record BodaccNotice(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("dateparution")] DateOnly? PublishedAt,
    [property: JsonPropertyName("typeavis")] string? Type,
    [property: JsonPropertyName("familleavis")] string? Family,
    [property: JsonPropertyName("registre")] string[]? Registry,
    [property: JsonPropertyName("listepersonnes")] string? People,
    [property: JsonPropertyName("modificationsgenerales")] string? Modifications);

internal sealed record BodaccPeople([property: JsonPropertyName("personne")] BodaccCompany? Company);

internal sealed record BodaccCompany(
    [property: JsonPropertyName("typePersonne")] string? Type,
    [property: JsonPropertyName("denomination")] string? Name,
    [property: JsonPropertyName("nomCommercial")] string? CommercialName,
    [property: JsonPropertyName("numeroImmatriculation")] BodaccRegistration? Registration,
    [property: JsonPropertyName("formeJuridique")] string? LegalForm,
    [property: JsonPropertyName("administration")] string? Administration,
    [property: JsonPropertyName("adresseSiegeSocial")] JsonElement RegisteredOffice);

internal sealed record BodaccRegistration([property: JsonPropertyName("numeroIdentification")] string? Identifier);

internal sealed record BodaccModification(
    [property: JsonPropertyName("descriptif")] string? Description,
    [property: JsonPropertyName("dateEffet")] DateOnly? EffectiveAt,
    [property: JsonPropertyName("dateCommencementActivite")] DateOnly? ActivityStartedAt);
