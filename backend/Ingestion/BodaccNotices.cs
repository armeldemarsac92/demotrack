using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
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
        CancellationToken token, bool requireComplete = false, bool includeRadiations = false)
    {
        var spaced = $"{siren[..3]} {siren[3..6]} {siren[6..]}";
        var fields = includeRadiations ? ProofFields + ",radiationaurcs" : ProofFields;
        return ReadDiscoveryNoticesAsync(client, $"(registre = '{siren}' or registre = '{spaced}')", fields,
            first, last, token, requireComplete, includeRadiations);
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
        DateOnly first, DateOnly last, CancellationToken token, bool requireComplete, bool includeRadiations = false)
    {
        var start = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var families = includeRadiations ? "'creation','modification','radiation'" : "'creation','modification'";
        var filter = $"{candidateFilter} and dateparution >= date'{start}' and dateparution <= date'{end}'"
            + $" and familleavis in ({families}) and typeavis = 'annonce'";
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
        if (ids.Length == 0 || last < first || ids.Any(id => id is not { Length: >= 10 and <= 32 } ||
            id[0] is not ('A' or 'B' or 'C') || !id.Skip(1).All(char.IsAsciiDigit)))
            return false;

        var references = ids.ToLookup(id => (Publication: $"BODACC {id[0]}", Issue: id[1..9], Notice: id[9..].TrimStart('0')));
        var start = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var inspectEntireHistory = requireComplete || reportCorrection is not null;
        var pages = await Task.WhenAll(references.Select(reference => reference.Key.Issue).Distinct(StringComparer.Ordinal)
            .Select(ReadIssueAsync));
        var corrected = new HashSet<string>(StringComparer.Ordinal);
        var incomplete = false;
        foreach (var (page, _) in pages)
        {
            if (page is not { Results: { } corrections } || corrections.Length != page.TotalCount ||
                corrections.Length > MaxCorrectionNotices)
            {
                if (!inspectEntireHistory)
                    return false;
                incomplete = true;
            }

            foreach (var correction in page?.Results ?? [])
            {
                BodaccPreviousNotice? previous;
                try
                {
                    previous = ReadEmbedded<BodaccPreviousNotice>(correction?.Previous);
                }
                catch (JsonException) when (inspectEntireHistory)
                {
                    previous = null;
                }

                if (previous is not
                    {
                        Publication: "BODACC A" or "BODACC B" or "BODACC C",
                        Issue: { Length: 8 } issue, Notice: { Length: > 0 } number
                    } ||
                    !issue.All(char.IsAsciiDigit) || !number.All(char.IsAsciiDigit))
                {
                    if (!inspectEntireHistory)
                        return false;
                    incomplete = true;
                    continue;
                }

                foreach (var id in references[(previous.Publication, issue, number.TrimStart('0'))])
                {
                    if (!inspectEntireHistory)
                        return false;
                    if (corrected.Add(id))
                        reportCorrection?.Invoke(id);
                }
            }
        }
        var errors = pages.Select(item => item.Error).OfType<Exception>().ToArray();
        var refusal = errors.FirstOrDefault(IsRefusal);
        var limited = errors.OfType<BodaccRetryAfterException>().MaxBy(error => error.Delay);
        if (refusal is not null && limited is not null)
            throw new BodaccHistoryIncompleteException(refused: true, retryAfter: limited.Delay);
        var failed = refusal ?? limited ?? errors.FirstOrDefault();
        if (failed is not null)
            ExceptionDispatchInfo.Throw(failed);
        if (requireComplete && incomplete)
            throw new BodaccHistoryIncompleteException();
        return !incomplete && corrected.Count == 0;

        async Task<(BodaccNoticePage<BodaccCorrection>? Page, Exception? Error)> ReadIssueAsync(string issue)
        {
            try
            {
                var page = await ReadPageAsync<BodaccCorrection>(client,
                    $"typeavis in ('annulation','rectificatif') and search(parutionavisprecedent,'{issue}') and "
                    + $"dateparution >= date'{start}' and dateparution <= date'{end}'",
                    "parutionavisprecedent", MaxCorrectionNotices, MaxResponseBytes, token, inspectEntireHistory);
                return (page, null);
            }
            catch (BodaccHistoryIncompleteException failure)
            {
                return (null, failure.Refused ? failure : null);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
            {
                // Consume verified corrections on the other pages before propagating a failed request.
                return (null, error);
            }
        }
    }

    internal static bool IsRefusal(Exception error) => error is BodaccHistoryIncompleteException { Refused: true }
        or HttpRequestException
    {
        StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
            and not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
    };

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
        {
            if (requireComplete)
                throw new BodaccHistoryIncompleteException(refused: true);
            return null;
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
            if (delay is { } retry && retry > TimeSpan.Zero)
                throw new BodaccRetryAfterException(retry, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new BodaccRetryAfterException(TimeSpan.FromMinutes(15), response.StatusCode);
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

internal sealed class BodaccRetryAfterException(TimeSpan delay, HttpStatusCode status)
    : HttpRequestException("Le BODACC a demandé de différer la prochaine requête.", null, status)
{
    public TimeSpan Delay { get; } = delay;
}

internal sealed class BodaccHistoryIncompleteException(bool refused = false, TimeSpan? retryAfter = null)
    : Exception("L’historique BODACC est incomplet ou illisible.")
{
    public bool Refused { get; } = refused;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed record BodaccNotice(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("dateparution")] DateOnly? PublishedAt,
    [property: JsonPropertyName("typeavis")] string? Type,
    [property: JsonPropertyName("familleavis")] string? Family,
    [property: JsonPropertyName("registre")] string[]? Registry,
    [property: JsonPropertyName("listepersonnes")] string? People,
    [property: JsonPropertyName("modificationsgenerales")] string? Modifications,
    [property: JsonPropertyName("radiationaurcs")] string? Radiation = null);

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
