using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Canonical;

namespace Demotrack.Ingestion;

internal sealed class LobbyingConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "lobbying";
    public const string ExportUrl = "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json";

    private const string Filename = "agora_repertoire_opendata.json";
    private const int MaxExportBytes = 256 * 1024 * 1024;
    private const int MaxPublicationBytes = 8 * 1024 * 1024;
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    internal static string OrganizationId(string type, string identifier) =>
        $"lobbying:org:{Uri.EscapeDataString(type)}:{Uri.EscapeDataString(identifier)}";

    internal static string? VerifiedSiren(string type, string identifier) =>
        type == "SIREN" && EntrepriseConnector.IsSiren(identifier) ? identifier : null;

    public async Task<LobbyingSnapshot> ReadAsync(CancellationToken cancellationToken, bool includeNamedRoles = false)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        activity?.SetTag("source", Source);
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var response = await client.GetAsync(ExportUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new InvalidDataException("La HATVP n’a pas renvoyé un export complet du répertoire.");
            }

            return await ParseResponseAsync(response.Content, includeNamedRoles, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Le téléchargement du répertoire HATVP a expiré.");
        }
    }

    private async Task<LobbyingSnapshot> ParseResponseAsync(
        HttpContent content, bool includeNamedRoles, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        if (content.Headers.ContentLength is 0 or > MaxExportBytes)
        {
            throw new InvalidDataException("La taille de l’export du répertoire HATVP est hors limites.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var buffered = 0;
        var totalBytes = 0L;
        var readerState = new JsonReaderState();
        var stage = ExportStage.Root;
        var organizations = new List<LobbyingOrganization>();

        while (true)
        {
            if (buffered == buffer.Length)
            {
                if (buffer.Length == MaxPublicationBytes)
                {
                    throw new InvalidDataException("Une publication du répertoire HATVP dépasse la limite de taille.");
                }

                Array.Resize(ref buffer, buffer.Length * 2);
            }

            var available = buffer.Length - buffered;
            var read = await input.ReadAtLeastAsync(buffer.AsMemory(buffered), available, false, cancellationToken);
            totalBytes += read;
            if (totalBytes > MaxExportBytes)
            {
                throw new InvalidDataException("Le flux du répertoire HATVP dépasse la limite de taille.");
            }

            hash.AppendData(buffer.AsSpan(buffered, read));
            buffered += read;
            var isFinal = read < available;
            var consumed = ParsePublications(buffer.AsSpan(0, buffered), isFinal, ref readerState, ref stage,
                organizations, includeNamedRoles, cancellationToken);
            if (isFinal)
            {
                break;
            }

            buffered -= consumed;
            buffer.AsSpan(consumed, buffered).CopyTo(buffer);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength is { } reportedLength && reportedLength != totalBytes)
        {
            throw new IOException("La taille reçue du répertoire HATVP diffère de la taille annoncée.");
        }

        if (stage != ExportStage.Complete || organizations.Count == 0)
        {
            throw new InvalidDataException("Le répertoire HATVP ne contient aucun export exploitable.");
        }

        var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        Telemetry.DownloadBytes.Add(totalBytes, SourceTag);
        var document = new SourceDocument(
            $"lobbying:{sha256}", "Haute Autorité pour la transparence de la vie publique",
            "Répertoire des représentants d’intérêts", Filename, ExportUrl,
            "Export JSON consolidé du répertoire des représentants d’intérêts", clock.GetUtcNow().ToString("O"), null,
            Filename, "Licence ouverte Etalab", sha256);
        return new LobbyingSnapshot(document, content.Headers.LastModified, organizations);
    }

    private static int ParsePublications(
        ReadOnlySpan<byte> buffer, bool isFinal, ref JsonReaderState state, ref ExportStage stage,
        List<LobbyingOrganization> organizations, bool includeNamedRoles, CancellationToken cancellationToken)
    {
        var reader = new Utf8JsonReader(buffer, isFinal, state);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var previous = reader;
                if (!reader.Read())
                {
                    break;
                }

                if (stage == ExportStage.Publications && reader.TokenType == JsonTokenType.StartObject)
                {
                    if (!JsonDocument.TryParseValue(ref reader, out var publication))
                    {
                        reader = previous;
                        break;
                    }

                    using (publication)
                    {
                        organizations.Add(ReadOrganization(publication.RootElement, organizations.Count, includeNamedRoles));
                    }

                    continue;
                }

                stage = stage switch
                {
                    ExportStage.Root when reader.TokenType == JsonTokenType.StartObject => ExportStage.Property,
                    ExportStage.Property when reader.TokenType == JsonTokenType.PropertyName &&
                        reader.ValueTextEquals("publications") => ExportStage.Array,
                    ExportStage.Array when reader.TokenType == JsonTokenType.StartArray => ExportStage.Publications,
                    ExportStage.Publications when reader.TokenType == JsonTokenType.EndArray => ExportStage.End,
                    ExportStage.End when reader.TokenType == JsonTokenType.EndObject => ExportStage.Complete,
                    _ => throw new InvalidDataException("La structure racine de l’export du répertoire HATVP a changé.")
                };
            }
        }
        catch (JsonException)
        {
            throw new InvalidDataException("L’export JSON du répertoire HATVP est invalide.");
        }

        state = reader.CurrentState;
        return checked((int)reader.BytesConsumed);
    }

    private static LobbyingOrganization ReadOrganization(JsonElement item, int index, bool includeNamedRoles)
    {
        var locator = $"$.publications[{index}]";
        var clients = ReadArray(item, "clients", locator, ReadClient);
        var exercises = ReadArray(item, "exercices", locator, ReadExercise);
        var category = OptionalObject(item, "categorieOrganisation");
        var declaredActivity = OptionalObject(item, "activites");
        var sectors = ReadArray(declaredActivity, "listSecteursActivites", $"{locator}.activites",
            static (sector, _) => RequireText(sector, "label"));
        LobbyingNamedRole[]? namedRoles = includeNamedRoles
            ?
            [
                .. ReadArray(item, "dirigeants", locator,
                    static (row, path) => ReadNamedRole(row, path, LobbyingRoleKind.Management)),
                .. ReadArray(item, "collaborateurs", locator,
                    static (row, path) => ReadNamedRole(row, path, LobbyingRoleKind.Representation))
            ]
            : null;
        return new LobbyingOrganization(RequireText(item, "typeIdentifiantNational"),
            RequireText(item, "identifiantNational"), RequireText(item, "denomination"),
            ReadText(category, "label"), sectors, clients, exercises, locator, namedRoles,
            includeNamedRoles ? ReadWebsiteOrigin(item) : null,
            includeNamedRoles ? ReadText(item, "nomUsage", preserveWhitespace: true) : null)
        {
            Website = includeNamedRoles ? OrganizationSite.From(ReadText(item, "lienSiteWeb")) : null,
            HasWebsite = includeNamedRoles && ReadText(item, "lienSiteWeb") is not null,
            Address = includeNamedRoles ? ReadPublicAddress(item) : null
        };
    }

    private static string? ReadWebsiteOrigin(JsonElement item) =>
        Uri.TryCreate(ReadText(item, "lienSiteWeb"), UriKind.Absolute, out var website)
        && website.Scheme is "http" or "https" && website.IsDefaultPort && website.UserInfo.Length == 0
        && website.HostNameType == UriHostNameType.Dns && website.IdnHost.Contains('.')
            ? website.GetLeftPart(UriPartial.Authority)
            : null;

    private static OrganizationAddress? ReadPublicAddress(JsonElement item)
    {
        if (ReadBoolean(item, "publierMonAdressePhysique") != true)
            return null;

        return OrganizationAddress.From(ReadPresenceText(item, "adresse"), ReadPresenceText(item, "codePostal"),
            ReadPresenceText(item, "ville"), CountryCode(ReadPresenceText(item, "pays")));
    }

    private static string? ReadPresenceText(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? CountryCode(string? country) => country is null ? null : ObservationNames.Normalize(country) switch
    {
        "fr" or "france" => "FR",
        { Length: 2 } code when code.All(char.IsAsciiLetter) => code.ToUpperInvariant(),
        _ => null
    };

    private static LobbyingNamedRole ReadNamedRole(JsonElement row, string locator, LobbyingRoleKind kind)
    {
        string? ReadField(string name) => row.ValueKind == JsonValueKind.Object &&
            row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return new LobbyingNamedRole(kind, ReadField("prenom"), ReadField("nom"), ReadField("fonction"),
            ReadField("civilite"), locator);
    }

    private static LobbyingClient ReadClient(JsonElement item, string locator) => new(
        RequireText(item, "typeIdentifiantNational"), RequireText(item, "identifiantNational"),
        RequireText(item, "denomination"), ReadBoolean(item, "ancienClient"), locator,
        ReadClientTimestamp(item, "dateAjout"), ReadClientTimestamp(item, "dateDesactivation"),
        DateOnly.TryParseExact(ReadClientDateText(item, "dateCessation"), "dd/MM/yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var ceasedOn) ? ceasedOn : null);

    private static DateTime? ReadClientTimestamp(JsonElement item, string name) =>
        DateTime.TryParseExact(ReadClientDateText(item, name), "dd-MM-yyyy HH:mm",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) ? timestamp : null;

    private static string? ReadClientDateText(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static LobbyingExercise ReadExercise(JsonElement wrapper, string locator)
    {
        var item = wrapper.GetProperty("publicationCourante");
        locator += ".publicationCourante";
        var start = ReadDate(item, "dateDebut");
        var end = ReadDate(item, "dateFin");
        if (end < start || !item.GetProperty("exerciceId").TryGetInt64(out var identifier) || identifier <= 0)
        {
            throw new InvalidDataException("Un exercice du répertoire HATVP a un identifiant ou des dates invalides.");
        }

        return new LobbyingExercise(identifier, start, end, ReadText(item, "publicationDate"),
            ReadText(item, "montantDepense"), ReadArray(item, "activites", locator, ReadActivity), locator);
    }

    private static LobbyingActivity ReadActivity(JsonElement wrapper, string locator)
    {
        var item = wrapper.GetProperty("publicationCourante");
        locator += ".publicationCourante";
        return new LobbyingActivity(RequireText(item, "identifiantFiche"), RequireText(item, "objet"),
            ReadText(item, "publicationDate"), ReadLabels(item, "domainesIntervention", locator),
            ReadArray(item, "actionsRepresentationInteret", locator, ReadAction), locator);
    }

    private static LobbyingAction ReadAction(JsonElement item, string locator) => new(
        ReadLabels(item, "actionsMenees", locator), ReadLabels(item, "reponsablesPublics", locator),
        ReadLabels(item, "decisionsConcernees", locator), ReadLabels(item, "tiers", locator), locator);

    private static string[] ReadLabels(JsonElement parent, string name, string locator) =>
        ReadArray(parent, name, locator, static (item, path) => item.GetString() ??
            throw new InvalidDataException($"Le libellé {path} du répertoire HATVP est invalide."));

    private static T[] ReadArray<T>(
        JsonElement parent, string name, string locator, Func<JsonElement, string, T> convert)
    {
        if (parent.ValueKind == JsonValueKind.Undefined ||
            !parent.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        var values = new T[array.GetArrayLength()];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = convert(array[index], $"{locator}.{name}[{index}]");
        }

        return values;
    }

    private static JsonElement OptionalObject(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null ? item : default;

    private static string? ReadText(JsonElement parent, string name, bool preserveWhitespace = false)
    {
        if (parent.ValueKind == JsonValueKind.Undefined || !parent.TryGetProperty(name, out var item))
        {
            return null;
        }

        var value = item.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : preserveWhitespace ? value : value.Trim();
    }

    private static string RequireText(JsonElement parent, string name) =>
        ReadText(parent, name) ?? throw new InvalidDataException($"Le champ {name} du répertoire HATVP est manquant.");

    private static bool? ReadBoolean(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? item.GetBoolean() : null;

    private static DateOnly ReadDate(JsonElement item, string name)
    {
        if (DateOnly.TryParseExact(ReadText(item, name), "dd-MM-yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date))
        {
            return date;
        }

        throw new InvalidDataException($"La date {name} du répertoire HATVP est invalide.");
    }

    private enum ExportStage { Root, Property, Array, Publications, End, Complete }
}

internal sealed record LobbyingSnapshot(
    SourceDocument Document, DateTimeOffset? ExportLastModified, IReadOnlyList<LobbyingOrganization> Organizations);

internal sealed record LobbyingOrganization(
    string IdentifierType, string Identifier, string Name, string? Category, string[] Sectors,
    IReadOnlyList<LobbyingClient> Clients, IReadOnlyList<LobbyingExercise> Exercises, string Locator,
    IReadOnlyList<LobbyingNamedRole>? NamedRoles = null, string? WebsiteOrigin = null, string? UsageName = null)
{
    internal OrganizationSite? Website { get; init; }
    internal bool HasWebsite { get; init; }
    internal OrganizationAddress? Address { get; init; }
}

internal enum LobbyingRoleKind { Management, Representation }

internal sealed record LobbyingNamedRole(
    LobbyingRoleKind Kind, string? GivenName, string? FamilyName, string? Function, string? Honorific, string Locator);

internal sealed record LobbyingClient(
    string IdentifierType, string Identifier, string Name, bool? IsFormer, string Locator,
    DateTime? AddedAt, DateTime? DeactivatedAt, DateOnly? CeasedOn);

internal sealed record LobbyingExercise(
    long Identifier, DateOnly StartsAt, DateOnly EndsAt, string? PublishedAt, string? ExpenseBandEuro,
    IReadOnlyList<LobbyingActivity> Activities, string Locator);

internal sealed record LobbyingActivity(
    string Identifier, string Subject, string? PublishedAt, string[] Domains,
    IReadOnlyList<LobbyingAction> Actions, string Locator);

internal sealed record LobbyingAction(
    string[] Types, string[] PublicOfficialCategories, string[] DecisionTypes, string[] Beneficiaries, string Locator);
