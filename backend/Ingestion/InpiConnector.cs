using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Demotrack.Ingestion;

internal enum InpiReadStatus
{
    NotConfigured,
    NotFound,
    OutsidePublicScope,
    Found
}

internal sealed record InpiReadResult(InpiReadStatus Status, InpiCompany? Company = null);

internal sealed record InpiCompany(
    SourceDocument Document, string Siren, string Denomination, string? LegalForm, string? Acronym,
    DateOnly? CreationDate, DateOnly? DissolutionDate, DateTimeOffset? SourceUpdatedAt,
    IReadOnlyList<InpiCorporateMandate> CorporateMandates)
{
    public const string Locator = "$.content.personneMorale";
}

internal sealed record InpiCorporateMandate(string HolderSiren, string RoleCode, DateOnly? EffectiveDate, string Locator);

internal sealed class InpiConnector(IHttpClientFactory clients, IConfiguration configuration, TimeProvider clock)
{
    public const string Source = "inpi";
    public const string AccessPrerequisite =
        "Activer la base RNE dans « Mes accès API / SFTP » avec un compte INPI Connect, accepter la licence RNE, puis configurer Inpi__Username et Inpi__Password.";

    private const string Api = "https://registre-national-entreprises.inpi.fr/api/";
    private const string License = "https://www.inpi.fr/sites/default/files/Licence%20donn%C3%A9es%20RNE_2024.pdf";
    private const int MaxLoginBytes = 32 * 1024;
    private const int MaxCompanyBytes = 4 * 1024 * 1024;
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);
    private readonly SemaphoreSlim requests = new(1);

    public static IHttpClientBuilder AddClient(IServiceCollection services) =>
        services.AddHttpClient(Source, client => client.BaseAddress = new Uri(Api))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });

    // Both the target and any retained mandate holders must be established and diffusible in the project scope.
    public async Task<InpiReadResult> ReadAsync(
        EntrepriseRecord scopedCompany, IReadOnlySet<string> confirmedDiffusibleHolders,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var username = configuration["Inpi:Username"];
        var password = configuration["Inpi:Password"];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return new(InpiReadStatus.NotConfigured);
        }

        var siren = scopedCompany.Siren;
        if (!IsSiren(siren))
        {
            throw new ArgumentException("Un SIREN attesté de neuf chiffres est requis.", nameof(scopedCompany));
        }

        await requests.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var client = clients.CreateClient(Source);
            if (client.BaseAddress != new Uri(Api))
            {
                throw new InvalidOperationException("Le client HTTP INPI doit être enregistré avec InpiConnector.AddClient.");
            }

            using var download = Telemetry.Activities.StartActivity("ingestion.download");
            download?.SetTag(SourceTag.Key, SourceTag.Value);
            var token = await AuthenticateAsync(client, username, password, timeout.Token);
            var path = "companies/" + siren;
            using var response = await ReadCompanyAsync(client, path, token, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new(InpiReadStatus.NotFound);
            }

            EnsureSuccess(response, "Lecture de la fiche RNE refusée par l’INPI.");
            var payload = await ReadPayloadAsync(response, MaxCompanyBytes, timeout.Token);
            Telemetry.DownloadBytes.Add(payload.Length, SourceTag);
            download?.Stop();

            timeout.Token.ThrowIfCancellationRequested();
            using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
            parse?.SetTag(SourceTag.Key, SourceTag.Value);
            using var json = JsonDocument.Parse(payload);
            return ParseCompany(json.RootElement, siren, Api + path, response.Content.Headers.LastModified, confirmedDiffusibleHolders);
        }
        catch (JsonException)
        {
            Telemetry.ProviderErrors.Add(1, SourceTag);
            throw new InvalidDataException("La réponse JSON de l’INPI est invalide.");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Telemetry.ProviderErrors.Add(1, SourceTag);
            throw;
        }
        finally
        {
            requests.Release();
        }
    }

    private static async Task<string> AuthenticateAsync(
        HttpClient client, string username, string password, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "sso/login")
        {
            Content = JsonContent.Create(new { username, password })
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccess(response, "Authentification INPI refusée. " + AccessPrerequisite);
        var payload = await ReadPayloadAsync(response, MaxLoginBytes, cancellationToken);
        using var json = JsonDocument.Parse(payload);
        return ReadString(json.RootElement, "token")
            ?? throw new InvalidDataException("Jeton absent de la réponse d’authentification INPI.");
    }

    private async Task<HttpResponseMessage> ReadCompanyAsync(
        HttpClient client, string path, string token, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (attempt > 0 || response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
            {
                return response;
            }

            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? retryAfter?.Date - clock.GetUtcNow() ?? TimeSpan.FromSeconds(1);
            if (delay > TimeSpan.FromSeconds(2))
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, clock, cancellationToken);
        }
    }

    private InpiReadResult ParseCompany(
        JsonElement root, string siren, string url, DateTimeOffset? sourceUpdatedAt,
        IReadOnlySet<string> confirmedDiffusibleHolders)
    {
        if (ReadString(root, "siren") != siren)
        {
            throw new InvalidDataException("Le SIREN de la réponse INPI diffère du SIREN demandé.");
        }

        var content = Field(root, "content");
        var person = Field(content, "personneMorale");
        if (ReadString(root, "diffusionINSEE") != "O" ||
            person.ValueKind != JsonValueKind.Object ||
            Field(content, "personnePhysique").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            return new(InpiReadStatus.OutsidePublicScope);
        }

        var identity = Field(person, "identite");
        var company = Field(identity, "entreprise");
        var denomination = ReadString(company, "denomination");
        if (denomination is null)
        {
            throw new InvalidDataException("La dénomination de la personne morale est absente de la réponse INPI.");
        }

        var legalForm = ReadString(company, "formeJuridique");
        var acronym = ReadString(Field(identity, "description"), "sigle");
        var creationDate = ReadDate(Field(content, "natureCreation"), "dateCreation");
        var dissolutionDate = ReadDate(Field(person, "detailCessationEntreprise"), "dateDissolutionDisparition");
        var mandates = ReadMandates(person, siren, confirmedDiffusibleHolders);
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new
        {
            siren, denomination, legalForm, acronym, creationDate, dissolutionDate, sourceUpdatedAt, mandates
        });
        var hash = Convert.ToHexStringLower(SHA256.HashData(evidence));
        var document = new SourceDocument(
            $"inpi:{siren}:{hash}", "INPI", "Registre national des entreprises – formalités",
            siren, url, denomination, clock.GetUtcNow().ToString("O"), null,
            "entreprise.json", License, hash);
        return new(InpiReadStatus.Found,
            new(document, siren, denomination, legalForm, acronym, creationDate, dissolutionDate, sourceUpdatedAt, mandates));
    }

    private static IReadOnlyList<InpiCorporateMandate> ReadMandates(
        JsonElement person, string siren, IReadOnlySet<string> confirmedDiffusibleHolders)
    {
        var mandates = new List<InpiCorporateMandate>();
        var powers = Field(Field(person, "composition"), "pouvoirs");
        if (powers.ValueKind != JsonValueKind.Array)
        {
            return mandates;
        }

        var index = -1;
        foreach (var power in powers.EnumerateArray())
        {
            index++;
            if (ReadString(power, "typeDePersonne") != "ENTREPRISE" ||
                Field(power, "individu").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                Field(power, "beneficiaireEffectif").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False) ||
                ReadString(power, "perimetre") is not (null or "ENTREPRISE") ||
                Field(power, "etablissementConcerne") is { ValueKind: JsonValueKind.Array } establishments &&
                establishments.GetArrayLength() > 0)
            {
                continue;
            }

            var holder = ReadString(Field(power, "entreprise"), "siren");
            if (!IsSiren(holder) || holder == siren || !confirmedDiffusibleHolders.Contains(holder))
            {
                continue;
            }

            var role = ReadString(power, "roleEntreprise");
            // Social mandates identified in the INPI dictionary. A power can also describe an associate or another role.
            if (role is "30" or "40" or "51" or "53" or "65" or "73")
            {
                mandates.Add(new(holder, role, ReadDate(power, "dateEffet"), $"{InpiCompany.Locator}.composition.pouvoirs[{index}]"));
            }
        }

        return mandates.DistinctBy(mandate => (mandate.HolderSiren, mandate.RoleCode, mandate.EffectiveDate)).ToArray();
    }

    private static void EnsureSuccess(HttpResponseMessage response, string message)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    private static async Task<byte[]> ReadPayloadAsync(
        HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        await response.Content.LoadIntoBufferAsync(maxBytes, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? ReadString(JsonElement value, string name)
    {
        var property = Field(value, name);
        var text = property.ValueKind == JsonValueKind.String ? property.GetString()?.Trim() : null;
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static DateOnly? ReadDate(JsonElement value, string name) =>
        DateOnly.TryParseExact(ReadString(value, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date) ? date : null;

    private static bool IsSiren([NotNullWhen(true)] string? value) =>
        value is { Length: 9 } && value != "000000000" && value.All(char.IsAsciiDigit);
}
