using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal static class BodaccNotices
{
    private const string Records = "https://bodacc-datadila.opendatasoft.com/api/explore/v2.1/catalog/datasets/annonces-commerciales/records";
    private const string EntityFields = "id,dateparution,registre,listepersonnes";
    private const string ModificationFields = ",familleavis,modificationsgenerales";
    private const string ProofFields = EntityFields + ModificationFields + ",typeavis";
    private const int MaxResponseBytes = 32 * 1024;
    private const int MaxDiscoveryNotices = 24;
    private const int MaxCorrectionNotices = 100;
    private static readonly JsonSerializerOptions SourceJson = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    public static async Task<BodaccNotice[]?> ReadAsync(HttpClient client, string firstId, string secondId,
        CancellationToken token)
    {
        var page = await ReadPageAsync<BodaccNotice>(client, $"id in ('{firstId}','{secondId}')", ProofFields,
            2, MaxResponseBytes, token);
        return page is { TotalCount: 2, Results.Length: 2 } &&
            page.Results.Count(result => result?.Id == firstId) == 1 &&
            page.Results.Count(result => result?.Id == secondId) == 1 ? page.Results : null;
    }

    public static Task<BodaccNotice[]> DiscoverBySirenAsync(HttpClient client, string siren, DateOnly first, DateOnly last,
        CancellationToken token, bool requireComplete = false)
    {
        var spaced = $"{siren[..3]} {siren[3..6]} {siren[6..]}";
        return ReadDiscoveryNoticesAsync(client, $"(registre = '{siren}' or registre = '{spaced}')", ProofFields,
            first, last, token, requireComplete);
    }

    public static Task<BodaccNotice[]> DiscoverByNameAsync(HttpClient client, string designation, DateOnly first, DateOnly last,
        CancellationToken token, bool requireComplete = false)
    {
        var name = designation.Trim();
        if (name.Length is 0 or > 180)
            return Task.FromResult(Array.Empty<BodaccNotice>());

        var literal = name.ToLowerInvariant().Replace("\\", "\\\\").Replace("'", "\\'");
        return ReadDiscoveryNoticesAsync(client, $"company = '{literal}'", ProofFields + ",lower(commercant) as company",
            first, last, token, requireComplete);
    }

    private static async Task<BodaccNotice[]> ReadDiscoveryNoticesAsync(HttpClient client, string candidateFilter, string fields,
        DateOnly first, DateOnly last, CancellationToken token, bool requireComplete)
    {
        var start = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var filter = $"{candidateFilter} and dateparution >= date'{start}' and dateparution <= date'{end}'"
            + " and familleavis in ('creation','modification') and typeavis = 'annonce'";
        var page = await ReadPageAsync<BodaccNotice>(client, filter, fields, MaxDiscoveryNotices, 8 * MaxResponseBytes,
            token, requireComplete);
        if (page is not { Results: { } notices } || notices.Length != page.TotalCount ||
            notices.Length > MaxDiscoveryNotices || notices.Any(notice => notice is not { Type: "annonce" }) ||
            notices.Select(notice => notice.Id).Distinct(StringComparer.Ordinal).Count() != notices.Length)
        {
            if (requireComplete)
                throw new BodaccHistoryIncompleteException();
            return [];
        }

        return notices;
    }

    public static async Task<bool> NoCorrectionAsync(HttpClient client, string[] ids, DateOnly first, DateOnly last,
        CancellationToken token, bool requireComplete = false, Action<string>? reportCorrection = null)
    {
        // The published ID concatenates the bulletin series, eight-digit issue and announcement number.
        if (ids.Length == 0 || ids.Any(id => id.Length < 10) || last < first)
            return false;

        var references = ids.ToLookup(id => (Publication: $"BODACC {id[0]}", Issue: id[1..9], Notice: id[9..].TrimStart('0')));
        var start = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var pages = await Task.WhenAll(references.Select(reference => reference.Key.Issue).Distinct(StringComparer.Ordinal)
            .Select(ReadIssueAsync));
        if (requireComplete)
        {
            var corrected = false;
            var incomplete = false;
            foreach (var page in pages)
            {
                if (page is not { Results: { } corrections } || corrections.Length != page.TotalCount ||
                    corrections.Length > MaxCorrectionNotices)
                {
                    if (reportCorrection is null)
                        throw new BodaccHistoryIncompleteException();
                    incomplete = true;
                }

                foreach (var correction in page?.Results ?? [])
                {
                    try
                    {
                        if (ReadRequiredEmbedded<BodaccPreviousNotice>(correction?.Previous) is not
                            { Publication: "BODACC A" or "BODACC B" or "BODACC C", Issue: { Length: 8 } issue,
                                Notice: { Length: > 0 } number } previous ||
                            !issue.All(char.IsAsciiDigit) || !number.All(char.IsAsciiDigit))
                            throw new BodaccHistoryIncompleteException();

                        foreach (var id in references[(previous.Publication, issue, number.TrimStart('0'))])
                        {
                            corrected = true;
                            reportCorrection?.Invoke(id);
                        }
                    }
                    catch (BodaccHistoryIncompleteException) when (reportCorrection is not null)
                    {
                        incomplete = true;
                    }
                }
            }
            if (incomplete)
                throw new BodaccHistoryIncompleteException();
            return !corrected;
        }

        return pages.All(page => page is { Results: { } corrections } && corrections.Length == page.TotalCount &&
            corrections.Length <= MaxCorrectionNotices && corrections.All(correction =>
                ReadEmbedded<BodaccPreviousNotice>(correction?.Previous) is
                    { Publication: "BODACC A" or "BODACC B" or "BODACC C", Issue: { Length: 8 } issue, Notice: { Length: > 0 } number }
                previous && issue.All(char.IsAsciiDigit) && number.All(char.IsAsciiDigit)
                && !references.Contains((previous.Publication, issue, number.TrimStart('0')))));

        async Task<BodaccNoticePage<BodaccCorrection>?> ReadIssueAsync(string issue)
        {
            try
            {
                return await ReadPageAsync<BodaccCorrection>(client,
                    $"typeavis in ('annulation','rectificatif') and search(parutionavisprecedent,'{issue}') and "
                    + $"dateparution >= date'{start}' and dateparution <= date'{end}'",
                    "parutionavisprecedent", MaxCorrectionNotices, MaxResponseBytes, token, requireComplete);
            }
            catch (BodaccHistoryIncompleteException) when (reportCorrection is not null)
            {
                return null;
            }
        }
    }

    private static async Task<BodaccNoticePage<T>?> ReadPageAsync<T>(HttpClient client, string filter, string fields,
        int limit, int maximumBytes, CancellationToken token, bool requireComplete = false)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.resolve");
        activity?.SetTag("source", "bodacc");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var url = new Uri(RecordsUrl(filter, fields, limit));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
            if (delay is { } retry && retry > TimeSpan.Zero)
                throw new BodaccRetryAfterException(retry);
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url ||
            response.Content.Headers.ContentType?.MediaType != "application/json")
            return null;

        try
        {
            await response.Content.LoadIntoBufferAsync(maximumBytes, timeout.Token);
            var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            return JsonSerializer.Deserialize<BodaccNoticePage<T>>(payload, SourceJson);
        }
        catch (JsonException) when (requireComplete)
        {
            throw new BodaccHistoryIncompleteException();
        }
        catch (HttpRequestException error) when (requireComplete && error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new BodaccHistoryIncompleteException();
        }
    }

    public static T? ReadEmbedded<T>(string? value) =>
        value is null ? default : JsonSerializer.Deserialize<T>(value, SourceJson);

    public static T ReadRequiredEmbedded<T>(string? value) where T : class
    {
        try
        {
            return ReadEmbedded<T>(value) ?? throw new BodaccHistoryIncompleteException();
        }
        catch (JsonException)
        {
            throw new BodaccHistoryIncompleteException();
        }
    }

    public static Dictionary<string, string?>? ReadOffice(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value.Deserialize<Dictionary<string, string?>>(SourceJson) : null;

    public static string EvidenceUrl(string id, bool includesModification) =>
        RecordsUrl($"id = '{id}'", includesModification ? EntityFields + ModificationFields : EntityFields, 2);

    private static string RecordsUrl(string filter, string fields, int limit) =>
        $"{Records}?where={Uri.EscapeDataString(filter)}&select={fields}&limit={limit.ToString(CultureInfo.InvariantCulture)}";

    private sealed record BodaccNoticePage<T>(
        [property: JsonPropertyName("total_count")] int? TotalCount,
        [property: JsonPropertyName("results")] T[]? Results);

    private sealed record BodaccCorrection([property: JsonPropertyName("parutionavisprecedent")] string? Previous);

    private sealed record BodaccPreviousNotice(
        [property: JsonPropertyName("nomPublication")] string? Publication,
        [property: JsonPropertyName("numeroParution")] string? Issue,
        [property: JsonPropertyName("numeroAnnonce")] string? Notice);
}

internal sealed class BodaccRetryAfterException(TimeSpan delay)
    : HttpRequestException("Le BODACC a demandé de différer la prochaine requête.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan Delay { get; } = delay;
}

internal sealed class BodaccHistoryIncompleteException()
    : Exception("L’historique BODACC est incomplet ou illisible.");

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
    [property: JsonPropertyName("dateCommencementActivite")] DateOnly? ActivityStartedAt)
{
    public bool Changes(string field)
    {
        const string changes = "Modification survenue sur ";
        return (Description ?? "").Split('.', StringSplitOptions.TrimEntries).Any(clause =>
            clause.Equals($"Modification de {field}", StringComparison.OrdinalIgnoreCase) ||
            clause.StartsWith(changes, StringComparison.OrdinalIgnoreCase) &&
            clause[changes.Length..].Split(',', StringSplitOptions.TrimEntries)
                .SelectMany(item => item.Split(" et ", StringSplitOptions.TrimEntries))
                .Contains(field, StringComparer.OrdinalIgnoreCase));
    }

    public bool TransformsTo(string legalForm) => Changes("la forme juridique") ||
        NamesNewForm("Transformation en ", legalForm) || NamesNewForm("Transformation de la société en ", legalForm);

    private bool NamesNewForm(string prefix, string legalForm)
    {
        var announced = prefix + legalForm;
        var description = Description?.Trim().TrimEnd('.');
        return string.Equals(description, announced, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(description, announced + " Augmentation de capital", StringComparison.OrdinalIgnoreCase);
    }
}
