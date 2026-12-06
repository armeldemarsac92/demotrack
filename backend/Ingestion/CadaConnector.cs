using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Ingestion;

internal sealed record CadaSubmission(string CollectionId, SourceDocument Document, string Origin, string Kind, string Locator,
    string? CommunicatedAt, string? UpdatedAt, IReadOnlyList<CadaAssertion> Assertions)
{
    public string Status => CadaConnector.PendingStatus;
}

internal sealed record CadaAssertion(string Id, string Reference, string Locator, string Role, string Organization,
    string? GivenName, string? FamilyName, string? SourcePersonReference, string? Scope, string? StartsAt, string? EndsAt)
{
    public string Status => CadaConnector.PendingStatus;
}

internal sealed class CadaConnector(TimeProvider clock)
{
    public const string Source = "cada";
    public const string PendingStatus = "needs_verification";
    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxDocumentBytes = 64 * 1024 * 1024;
    private const int MaxAssertions = 500;
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 4
    };

    // Both paths are supplied by the host operator. URLs are only provenance metadata.
    // The operator enters only professional fields and the locations where they appear.
    public async Task<CadaSubmission> ReadAsync(string manifestPath, string documentPath, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        try
        {
            token.ThrowIfCancellationRequested();
            var manifest = await ReadManifestAsync(manifestPath, token);
            var submission = Validate(manifest, token);
            var actualHash = await HashDocumentAsync(documentPath, token);
            if (!string.Equals(actualHash, submission.Document.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("L’empreinte de la pièce locale ne correspond pas au manifeste CADA.");
            }

            Telemetry.Records.Add(submission.Assertions.Count, new("source", Source), new("outcome", PendingStatus));
            return submission;
        }
        catch (JsonException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw new InvalidDataException("Le manifeste CADA ne respecte pas le format JSON attendu.");
        }
        catch (InvalidDataException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw new InvalidDataException("Impossible de lire les fichiers locaux de l’import CADA.");
        }
    }

    private static async Task<Manifest> ReadManifestAsync(string path, CancellationToken token)
    {
        await using var file = OpenLocalFile(path, MaxManifestBytes);
        var buffer = new byte[file.Length];
        await file.ReadExactlyAsync(buffer, token);
        if (file.ReadByte() != -1)
        {
            throw new InvalidDataException("La taille du manifeste CADA a changé pendant sa lecture.");
        }

        return JsonSerializer.Deserialize<Manifest>(buffer, ManifestJson)
            ?? throw new InvalidDataException("Le manifeste CADA est vide.");
    }

    private CadaSubmission Validate(Manifest manifest, CancellationToken token)
    {
        if (manifest.Origin is not ("cada_communication" or "official_publication") ||
            manifest.Kind is not ("organisation_chart" or "officials_list" or "job_description" or
                "signature_delegation" or "professional_notice"))
        {
            throw new InvalidDataException("L’origine ou le type du document CADA est invalide.");
        }

        var producer = RequiredText(manifest.Producer, "producer", 200);
        var reference = RequiredText(manifest.Reference, "reference", 180);
        var hash = manifest.Sha256;
        if (hash?.Length != 64 || !hash.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("Le manifeste CADA doit contenir une empreinte SHA-256 hexadécimale.");
        }

        hash = hash.ToLowerInvariant();
        var sourceReference = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{producer}\n{reference}")));
        var document = new SourceDocument($"{Source}:{sourceReference}:{hash}", producer, "Documents administratifs — import manuel",
            reference, OfficialUrl(manifest.OfficialUrl), RequiredText(manifest.Title, "title", 240),
            clock.GetUtcNow().ToString("O"), AttestedDate(manifest.PublishedAt, "publishedAt"),
            "piece-locale", RequiredText(manifest.ReuseTerms, "reuseTerms", 300), hash);
        return new CadaSubmission($"{Source}:{sourceReference}", document, manifest.Origin, manifest.Kind, RequiredText(manifest.Locator, "locator", 120),
            AttestedDate(manifest.CommunicatedAt, "communicatedAt"), AttestedDate(manifest.UpdatedAt, "updatedAt"),
            ReadAssertions(manifest.Assertions, document.Id, token));
    }

    private static IReadOnlyList<CadaAssertion> ReadAssertions(ManifestAssertion?[]? input, string documentId,
        CancellationToken token)
    {
        if (input is not { Length: <= MaxAssertions })
        {
            throw new InvalidDataException("Le manifeste CADA doit contenir au plus 500 assertions explicites.");
        }

        var references = new HashSet<string>(StringComparer.Ordinal);
        var assertions = new List<CadaAssertion>(input.Length);
        foreach (var assertion in input)
        {
            token.ThrowIfCancellationRequested();
            if (assertion is null)
            {
                throw new InvalidDataException("Une assertion CADA est vide.");
            }

            var reference = RequiredText(assertion.Reference, "assertions.reference", 120);
            if (!references.Add(reference))
            {
                throw new InvalidDataException("Une référence d’assertion CADA apparaît plusieurs fois.");
            }

            assertions.Add(new CadaAssertion($"{documentId}:{reference}", reference,
                RequiredText(assertion.Locator, "assertions.locator", 120),
                RequiredText(assertion.Role, "assertions.role", 180), RequiredText(assertion.Organization, "assertions.organization", 200),
                OptionalText(assertion.GivenName, "assertions.givenName", 100),
                OptionalText(assertion.FamilyName, "assertions.familyName", 100),
                OptionalText(assertion.SourcePersonReference, "assertions.sourcePersonReference", 120),
                OptionalText(assertion.Scope, "assertions.scope", 240), AttestedDate(assertion.StartsAt, "assertions.startsAt"),
                AttestedDate(assertion.EndsAt, "assertions.endsAt")));
        }

        return assertions.AsReadOnly();
    }

    private static string RequiredText(string? value, string field, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl))
        {
            throw new InvalidDataException($"Le champ CADA {field} est manquant ou invalide.");
        }

        return value.Trim();
    }

    private static string? OptionalText(string? value, string field, int maxLength) =>
        value is null ? null : RequiredText(value, field, maxLength);

    private static string? AttestedDate(string? value, string field)
    {
        if (value is null)
        {
            return null;
        }

        var fullDate = value.Length switch
        {
            4 => value + "-01-01",
            7 => value + "-01",
            _ => value
        };
        if (!DateOnly.TryParseExact(fullDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new InvalidDataException($"La date attestée CADA {field} est invalide.");
        }

        return value;
    }

    private static string OfficialUrl(string? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(RequiredText(value, "officialUrl", 1024), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback ||
            uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("L’URL de provenance CADA doit être une URL HTTPS publique sans authentification.");
        }

        return uri.AbsoluteUri;
    }

    private static FileStream OpenLocalFile(string path, int maxBytes)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("L’import CADA attend des fichiers locaux ordinaires.");
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is > 0 && file.Length <= maxBytes)
        {
            return file;
        }

        file.Dispose();
        throw new InvalidDataException("La taille d’un fichier local CADA est invalide.");
    }

    private static async Task<string> HashDocumentAsync(string path, CancellationToken token)
    {
        await using var file = OpenLocalFile(path, MaxDocumentBytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long totalBytes = 0;
        while (await file.ReadAsync(buffer, token) is > 0 and var read)
        {
            totalBytes += read;
            if (totalBytes > MaxDocumentBytes)
            {
                throw new InvalidDataException("La pièce locale CADA dépasse la taille maximale.");
            }

            hash.AppendData(buffer.AsSpan(0, read));
        }

        if (totalBytes == 0)
        {
            throw new InvalidDataException("La pièce locale CADA est vide.");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private sealed record Manifest(string? Origin, string? Kind, string? Producer, string? Reference, string? Title,
        string? OfficialUrl, string? PublishedAt, string? CommunicatedAt, string? UpdatedAt, string? ReuseTerms,
        string? Sha256, string? Locator, ManifestAssertion?[]? Assertions);

    private sealed record ManifestAssertion(string? Reference, string? Locator, string? Role, string? Organization,
        string? GivenName, string? FamilyName, string? SourcePersonReference, string? Scope, string? StartsAt, string? EndsAt);
}
