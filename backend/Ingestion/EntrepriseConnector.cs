using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal sealed record EntrepriseRecord(
    SourceDocument Document, string Siren, string Denomination, string? Sigle, string? ActivitePrincipale,
    string NatureJuridique, string EtatAdministratif, DateOnly? DateCreation, DateOnly? DateFermeture,
    string? SiretSiege)
{
    public const string Locator = "$.results[0]";
}

internal sealed record EntrepriseObservation(
    string Siren, string Outcome, SourceDocument? Document = null, EntrepriseRecord? Company = null)
{
    public const string Found = "checked";
    public const string Restricted = "restricted";
    public const string NoResult = "no-result";
    public const string OutsideScope = "outside-scope";
}

internal sealed record CorporateCandidates(string Url, string[] Sirens, int Total, int Received, string Sha256);

internal sealed class EntrepriseRetryAfterException(HttpStatusCode status, TimeSpan delay)
    : HttpRequestException("L’API Recherche d’entreprises a différé la prochaine requête.", null, status)
{
    public TimeSpan Delay { get; } = delay;
}

internal sealed class EntrepriseConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "entreprises";
    private const string SearchUrl = "https://recherche-entreprises.api.gouv.fr/search?q=";
    private const int CandidatesPageSize = 5;
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    // The singleton shares the provider's limit and cooldown across its callers.
    private readonly SemaphoreSlim requests = new(1);
    private long cooldownStarted;
    private TimeSpan cooldown;
    private HttpStatusCode? cooldownStatus;

    public async Task<EntrepriseRecord?> ReadAsync(string siren, CancellationToken cancellationToken) =>
        (await ObserveAsync(siren, cancellationToken))?.Company;

    public async Task<EntrepriseObservation?> ObserveAsync(string siren, CancellationToken cancellationToken)
    {
        if (!IsSiren(siren))
        {
            throw new ArgumentException("Un SIREN valide de neuf chiffres est requis.", nameof(siren));
        }

        var url = SearchUrl + siren;
        var payload = await DownloadAsync(url, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        using var json = JsonDocument.Parse(payload);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array || !root.TryGetProperty("total_results", out var totalResults) ||
            totalResults.ValueKind != JsonValueKind.Number || !totalResults.TryGetInt32(out var count) ||
            count < 0 || count != results.GetArrayLength())
        {
            throw new InvalidDataException("La réponse de l’API Recherche d’entreprises est incohérente.");
        }

        if (count == 0)
        {
            return new EntrepriseObservation(siren, EntrepriseObservation.NoResult);
        }
        if (count != 1)
        {
            return null;
        }

        var result = results[0];
        if (result.ValueKind != JsonValueKind.Object || ReadString(result, "siren") != siren)
        {
            return null;
        }

        var diffusion = ReadString(result, "statut_diffusion");
        if (diffusion is "P" or "N")
        {
            return NonPublicObservation(siren, url, EntrepriseObservation.Restricted);
        }
        if (diffusion != "O")
        {
            return null;
        }

        var denomination = (ReadString(result, "nom_raison_sociale") ?? ReadString(result, "nom_complet"))?.Trim();
        var sigle = ReadString(result, "sigle")?.Trim();
        if ((denomination is not null && IsProtected(denomination)) || (sigle is not null && IsProtected(sigle)))
        {
            return NonPublicObservation(siren, url, EntrepriseObservation.Restricted);
        }

        var nature = ReadLegalForm(result);
        if (IsIndividual(result) || (nature is not null && nature[0] < '3'))
        {
            return NonPublicObservation(siren, url, EntrepriseObservation.OutsideScope);
        }

        if (nature is null)
        {
            return null;
        }

        var state = ReadString(result, "etat_administratif");
        var activityCode = ReadString(result, "activite_principale");
        if (denomination is null || state is not ("A" or "C") ||
            (activityCode is not null && !IsActivityCode(activityCode)))
        {
            throw new InvalidDataException("Métadonnées de l’unité légale invalides dans la réponse Recherche d’entreprises.");
        }

        var created = ReadDate(result, "date_creation");
        var closed = ReadDate(result, "date_fermeture");
        var headquarters = ReadHeadquarters(result, siren);

        // Fingerprint the retained fields, which are stable across unrelated changes in the API result.
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new
        {
            siren,
            denomination,
            sigle,
            activityCode,
            nature,
            state,
            created,
            closed,
            headquarters
        });
        var hash = Convert.ToHexStringLower(SHA256.HashData(evidence));
        var document = new SourceDocument(
            $"entreprises:{siren}:{hash}", "Annuaire des Entreprises / DINUM", "API Recherche d’entreprises",
            siren, url, denomination, clock.GetUtcNow().ToString("O"), null, "search.json",
            "Données agrégées, licence selon la source primaire", hash);
        return new EntrepriseObservation(siren, EntrepriseObservation.Found, document,
            new EntrepriseRecord(document, siren, denomination,
                sigle, activityCode, nature, state, created, closed, headquarters));
    }

    private EntrepriseObservation NonPublicObservation(string siren, string url, string outcome)
    {
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new { siren, diffusion = outcome });
        var hash = Convert.ToHexStringLower(SHA256.HashData(evidence));
        var title = outcome == EntrepriseObservation.OutsideScope ? "Contrôle d’éligibilité" : "Contrôle de diffusion";
        var document = new SourceDocument(
            $"entreprises:{siren}:{hash}", "Annuaire des Entreprises / DINUM", "API Recherche d’entreprises",
            siren, url, title, clock.GetUtcNow().ToString("O"), null,
            "search.json", "Données agrégées, licence selon la source primaire", hash);
        return new EntrepriseObservation(siren, outcome, document);
    }

    public async Task<CorporateCandidates> FindCorporateCandidatesAsync(string name, CancellationToken token, int page = 1)
    {
        const string invalidResponse = "La réponse de recherche des unités légales est incohérente.";
        if (page < 1)
        {
            throw new InvalidDataException(invalidResponse);
        }

        var url = SearchUrl + Uri.EscapeDataString(name) + "&per_page=" + CandidatesPageSize.ToString(CultureInfo.InvariantCulture);
        if (page > 1)
        {
            url += "&page=" + page.ToString(CultureInfo.InvariantCulture);
        }

        var payload = await DownloadAsync(url, token);
        token.ThrowIfCancellationRequested();
        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array || !root.TryGetProperty("total_results", out var totalResults) ||
                totalResults.ValueKind != JsonValueKind.Number || !totalResults.TryGetInt32(out var total) || total < 0)
            {
                throw new InvalidDataException(invalidResponse);
            }

            var totalPages = (int)(((long)total + CandidatesPageSize - 1) / CandidatesPageSize);
            var received = results.GetArrayLength();
            // A correctly numbered page can become empty when the index shrinks between requests.
            var expected = Math.Clamp(total - (page - 1L) * CandidatesPageSize, 0, CandidatesPageSize);
            if (received != expected ||
                !MatchesPagination(root, "page", page, required: page > 1 || totalPages > 1) ||
                !MatchesPagination(root, "per_page", CandidatesPageSize) ||
                !MatchesPagination(root, "total_pages", totalPages) ||
                results.EnumerateArray().Any(result => result.ValueKind != JsonValueKind.Object))
            {
                throw new InvalidDataException(invalidResponse);
            }

            var candidates = results.EnumerateArray().Where(result =>
                ReadString(result, "statut_diffusion") == "O" && CorporateLegalForm(result) is not null)
                .Select(result => ReadString(result, "siren")).OfType<string>()
                .Where(IsSiren).Distinct(StringComparer.Ordinal).ToArray();
            return new CorporateCandidates(url, candidates, total, received, Convert.ToHexStringLower(SHA256.HashData(payload)));
        }
        catch (JsonException)
        {
            throw new InvalidDataException(invalidResponse);
        }
    }

    private static bool MatchesPagination(JsonElement root, string property, int expected, bool required = false) =>
        root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var actual) && actual == expected
            : !required;

    private static string? CorporateLegalForm(JsonElement result)
    {
        var nature = ReadLegalForm(result);
        return nature is not null && nature[0] >= '3' && !IsIndividual(result) ? nature : null;
    }

    private static string? ReadLegalForm(JsonElement result)
    {
        var nature = ReadString(result, "nature_juridique");
        return nature is { Length: 4 } && nature.All(char.IsAsciiDigit) ? nature : null;
    }

    private static bool IsIndividual(JsonElement result) =>
        result.TryGetProperty("complements", out var complements) &&
        complements.ValueKind == JsonValueKind.Object &&
        complements.TryGetProperty("est_entrepreneur_individuel", out var individual) &&
        individual.ValueKind == JsonValueKind.True;

    private async Task<byte[]> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        using var client = clients.CreateClient(Source);
        await requests.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = cooldown == TimeSpan.Zero ? TimeSpan.Zero : cooldown - clock.GetElapsedTime(cooldownStarted);
                if (wait > TimeSpan.Zero && (cooldownStatus == HttpStatusCode.TooManyRequests || wait > MaxRetryWait))
                {
                    throw new EntrepriseRetryAfterException(cooldownStatus ?? HttpStatusCode.TooManyRequests, wait);
                }

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, clock, cancellationToken);
                }

                SetCooldown(RequestInterval);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
                        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                        Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
                        return payload;
                    }

                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or
                        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                    {
                        var retryAfter = response.Headers.RetryAfter;
                        var delay = retryAfter?.Delta ?? (retryAfter?.Date - clock.GetUtcNow()) ?? TimeSpan.FromSeconds(attempt);
                        delay = delay < RequestInterval ? RequestInterval : delay;
                        SetCooldown(delay, response.StatusCode);
                        if (response.StatusCode != HttpStatusCode.TooManyRequests && attempt < MaxAttempts && delay <= MaxRetryWait)
                        {
                            continue;
                        }
                        throw new EntrepriseRetryAfterException(response.StatusCode, delay);
                    }

                    response.EnsureSuccessStatusCode();
                }
                catch (HttpRequestException exception) when (attempt < MaxAttempts && exception.StatusCode is null &&
                    exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
                {
                    SetCooldown(TimeSpan.FromSeconds(attempt));
                }
                catch (OperationCanceledException) when (attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
                {
                    SetCooldown(TimeSpan.FromSeconds(attempt));
                }
            }
        }
        finally
        {
            requests.Release();
        }
    }

    private void SetCooldown(TimeSpan duration, HttpStatusCode? status = null)
    {
        cooldown = duration;
        cooldownStatus = status;
        cooldownStarted = clock.GetTimestamp();
    }

    public static bool IsSiren(string? siren)
    {
        if (siren is not { Length: 9 } || siren == "000000000" || !siren.All(char.IsAsciiDigit))
        {
            return false;
        }

        return HasValidChecksum(siren);
    }

    public static bool IsSiret(string? siret)
    {
        if (siret is not { Length: 14 } || !siret.All(char.IsAsciiDigit))
        {
            return false;
        }

        var siren = siret[..9];
        // Establishments of La Poste can use a checksum divisible by five.
        return (siren == "356000000" && siret.Sum(digit => digit - '0') % 5 == 0) ||
            (IsSiren(siren) && HasValidChecksum(siret));
    }

    private static bool HasValidChecksum(ReadOnlySpan<char> digits)
    {
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            var value = (digits.Length - 1 - index) % 2 == 0 ? digit : digit * 2;
            sum += value > 9 ? value - 9 : value;
        }

        return sum % 10 == 0;
    }

    private static bool IsActivityCode(string value) => value is [var first, var second, '.', var third, var fourth, var suffix] &&
        char.IsAsciiDigit(first) && char.IsAsciiDigit(second) && char.IsAsciiDigit(third) &&
        char.IsAsciiDigit(fourth) && char.IsAsciiLetterUpper(suffix);

    private static bool IsProtected(string value) => value.Contains("[PROTÉGÉ]", StringComparison.OrdinalIgnoreCase);

    private static string? ReadHeadquarters(JsonElement result, string siren)
    {
        if (!result.TryGetProperty("siege", out var headquarters) || headquarters.ValueKind != JsonValueKind.Object ||
            !headquarters.TryGetProperty("est_siege", out var isHeadquarters) || isHeadquarters.ValueKind != JsonValueKind.True ||
            ReadString(headquarters, "statut_diffusion_etablissement") != "O")
        {
            return null;
        }

        var siret = ReadString(headquarters, "siret");
        return siret is not null && IsSiret(siret) && siret.StartsWith(siren, StringComparison.Ordinal)
            ? siret : null;
    }

    private static string? ReadString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"Le champ {name} de la réponse Recherche d’entreprises est invalide.");
        }

        var text = property.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static DateOnly? ReadDate(JsonElement value, string name)
    {
        var text = ReadString(value, name);
        if (text is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        throw new InvalidDataException($"Le champ {name} de la réponse Recherche d’entreprises est invalide.");
    }
}
