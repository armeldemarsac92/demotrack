using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record DecpTitulaire(string TypeIdentifiant, string Id, bool IdentifierValid, string Locator);

internal sealed record DecpModification(int Id, DateOnly? DateNotification, DateOnly? DatePublication,
    decimal? Montant, int? DureeMois, IReadOnlyList<DecpTitulaire> Titulaires, string Locator);

internal sealed record DecpRecord(SourceDocument Document, string Locator, string MarketId, string BuyerSiret, bool BuyerIdentifierValid,
    string VersionHash, string? Provider, string? Nature, string? Objet, string? CodeCpv, string? Procedure,
    DateOnly? DateNotification, DateOnly? DatePublication, decimal? Montant, int? DureeMois,
    IReadOnlyList<DecpTitulaire> Titulaires, IReadOnlyList<DecpModification> Modifications);
internal sealed record DecpEdition(string Month, string Url, string? PublishedAt);

internal sealed partial class DecpConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "decp";
    private const string DatasetId = "5cd57bf68b4c4179299eb0e9";
    private const string DatasetSlug = "donnees-essentielles-de-la-commande-publique-fichiers-consolides";
    private const int MaxCatalogBytes = 1024 * 1024;
    private const int MaxFileBytes = 256 * 1024 * 1024;
    private const int MaxRecordBytes = 4 * 1024 * 1024;
    private const int BufferBytes = 64 * 1024;

    internal sealed record Resource(Guid Id, string Filename, Uri DownloadUrl, int Size, string? PublishedAt,
        string? CatalogSha1);

    // The named client must have automatic redirects disabled.
    public async IAsyncEnumerable<DecpRecord> ReadAsync(string period,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<Resource, CancellationToken, Task<bool>>? skipUnchangedArchive = null)
    {
        var annual = period is { Length: 4 } && TryEditionDate(period + "-01", out _);
        if (!annual && (period is not { Length: 7 } || !TryEditionDate(period, out _)))
        {
            throw new ArgumentException("La période DECP doit être au format AAAA ou AAAA-MM.", nameof(period));
        }

        var spoolOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
        {
            spoolOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var spool = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), spoolOptions);
        var document = await ReadFileAsync($"decp-{period}.json", spool, annual ? skipUnchangedArchive : null,
            cancellationToken);
        if (document is null)
        {
            yield break;
        }

        spool.Position = 0;

        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        // The spool supplies exact file provenance before any record is emitted.
        var reader = new MarketReader(annual);
        var received = 0;
        var rejected = 0;
        var invalidFields = 0;
        var invalidLegalIdentifiers = 0;
        var excludedIdentifiers = 0;
        var dateConflicts = 0;
        var redactedObjects = 0;
        try
        {
            while (await reader.ReadAsync(spool, cancellationToken) is { } item)
            {
                using var json = item;
                var market = json.RootElement;
                var index = received++;
                var buyer = ReadText(Property(market, "acheteur"), "id");
                var marketId = ReadText(market, "id");
                if (!IsIdentifier(buyer, 14) || marketId is null)
                {
                    rejected++;
                    continue;
                }

                var locator = $"{reader.MarketPath}[{index}]";
                var buyerIdentifierValid = IsValidLegalIdentifier("SIRET", buyer!);
                invalidLegalIdentifiers += buyerIdentifierValid ? 0 : 1;
                var holders = ReadHolders(market, locator, annual, ref invalidFields, ref invalidLegalIdentifiers,
                    ref excludedIdentifiers);
                var modifications = ReadModifications(market, locator, annual, ref invalidFields,
                    ref invalidLegalIdentifiers, ref excludedIdentifiers);
                var notification = ReadDate(market, "dateNotification", ref invalidFields);
                var publication = ReadDate(market, "datePublicationDonnees", ref invalidFields);
                dateConflicts += modifications.Count(modification => modification.DateNotification > modification.DatePublication);
                dateConflicts += notification > publication ? 1 : 0;
                var publishedObject = ReadText(market, "objet");
                var marketObject = publishedObject is null ? null : ContactDetails().Replace(publishedObject, "[coordonnées masquées]");
                redactedObjects += publishedObject != marketObject ? 1 : 0;
                yield return new DecpRecord(document, locator, marketId, buyer!, buyerIdentifierValid, reader.RecordHash!,
                    ReadText(market, "source"), ReadText(market, "nature"), marketObject,
                    ReadText(market, "codeCPV"), ReadText(market, "procedure"), notification, publication,
                    ReadAmount(market, annual, ref invalidFields), ReadDuration(market, annual, ref invalidFields),
                    holders, modifications);
            }
        }
        finally
        {
            Count("received", received);
            Count("rejected", rejected);
            Count("invalid_field", invalidFields);
            Count("invalid_legal_identifier", invalidLegalIdentifiers);
            Count("excluded_identifier", excludedIdentifiers);
            Count("date_conflict", dateConflicts);
            Count("redacted_object", redactedObjects);
        }
    }

    private async Task<SourceDocument?> ReadFileAsync(string filename, Stream spool,
        Func<Resource, CancellationToken, Task<bool>>? skipUnchangedArchive, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var resources = await ReadCatalogueAsync(client, timeout.Token);
            var resource = Resolve(resources, filename);
            if (skipUnchangedArchive is not null && await skipUnchangedArchive(resource, timeout.Token))
            {
                return null;
            }

            return await DownloadAsync(client, resource, spool, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Le délai de téléchargement du fichier DECP a été dépassé.");
        }
    }

    public async Task<DecpEdition[]> ReadEditionsAsync(DateOnly today, IReadOnlyCollection<string> followed,
        CancellationToken token)
    {
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var resources = await ReadCatalogueAsync(client, timeout.Token);
        var latest = resources.EnumerateArray().Where(IsMainJson)
            .Select(resource => ReadText(resource, "title"))
            .Where(name => TryMonthlyFilename(name, out var month) && month <= today)
            .Max(StringComparer.Ordinal)
            ?? throw new InvalidDataException("Aucune édition mensuelle DECP dans le catalogue attendu.");
        return followed.Where(filename => TryMonthlyFilename(filename, out _)).Append(latest)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(filename =>
        {
            var resource = Resolve(resources, filename);
            return new DecpEdition(filename[5..12], resource.DownloadUrl.AbsoluteUri, resource.PublishedAt);
        }).ToArray();
    }

    private static async Task<JsonElement> ReadCatalogueAsync(HttpClient client, CancellationToken token)
    {
        using var response = await client.GetAsync($"https://www.data.gouv.fr/api/1/datasets/{DatasetId}/",
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxCatalogBytes, token);
        using var catalog = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = catalog.RootElement;
        var resources = Property(root, "resources");
        if (ReadText(root, "id") != DatasetId || ReadText(root, "license") != "fr-lo" ||
            resources.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Le catalogue officiel DECP ne correspond pas au jeu attendu.");
        }

        return resources.Clone();
    }

    private static bool TryEditionDate(string month, out DateOnly date) =>
        DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryMonthlyFilename(string? filename, out DateOnly month)
    {
        month = default;
        return filename is { Length: 17 } && filename.StartsWith("decp-", StringComparison.Ordinal) &&
            filename.EndsWith(".json", StringComparison.Ordinal) && TryEditionDate(filename[5..12], out month);
    }

    private static bool IsMainJson(JsonElement resource) =>
        ReadText(resource, "format") == "json" && ReadText(resource, "type") == "main";

    private static Resource Resolve(JsonElement resources, string filename)
    {
        var matches = resources.EnumerateArray().Where(resource => IsMainJson(resource) &&
            ReadText(resource, "title") == filename).ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidDataException($"La ressource JSON officielle DECP {filename} est absente ou ambiguë.");
        }

        var match = matches[0];
        var size = Property(match, "filesize");
        if (!Guid.TryParseExact(ReadText(match, "id"), "D", out var id) ||
            size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out var length) ||
            length is <= 0 or > MaxFileBytes ||
            !Uri.TryCreate(ReadText(match, "url"), UriKind.Absolute, out var url) ||
            !IsEligibleDownload(url, filename))
        {
            throw new InvalidDataException("Les métadonnées de la ressource DECP sont invalides.");
        }

        var checksum = Property(match, "checksum");
        var sha1 = ReadText(checksum, "type") == "sha1" ? ReadText(checksum, "value") : null;
        return new Resource(id, filename, url, length, ReadText(match, "last_modified"), sha1);
    }

    private async Task<SourceDocument> DownloadAsync(HttpClient client, Resource resource, Stream spool,
        CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        activity?.SetTag("source", Source);
        var address = new Uri($"https://www.data.gouv.fr/api/1/datasets/r/{resource.Id:D}");
        using var redirect = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
        if (redirect.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
            redirect.Headers.Location is not { IsAbsoluteUri: true } target ||
            target.AbsoluteUri != resource.DownloadUrl.AbsoluteUri)
        {
            throw new InvalidDataException("La redirection officielle DECP ne correspond pas au fichier du catalogue.");
        }

        using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is { } expected && expected != resource.Size)
        {
            throw new InvalidDataException("Le fichier DECP ne correspond pas à la taille annoncée.");
        }

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha1 = resource.CatalogSha1 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[BufferBytes];
        var downloaded = 0;
        while (await input.ReadAsync(buffer, token) is > 0 and var read)
        {
            downloaded += read;
            if (downloaded > resource.Size)
            {
                throw new InvalidDataException("Le fichier DECP dépasse la taille annoncée.");
            }

            sha256.AppendData(buffer, 0, read);
            sha1?.AppendData(buffer, 0, read);
            await spool.WriteAsync(buffer.AsMemory(0, read), token);
        }

        Telemetry.DownloadBytes.Add(downloaded, new KeyValuePair<string, object?>("source", Source));
        if (downloaded != resource.Size || sha1 is not null &&
            !string.Equals(Convert.ToHexStringLower(sha1.GetHashAndReset()), resource.CatalogSha1, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("L’intégrité du fichier DECP ne correspond pas au catalogue officiel.");
        }

        var hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
        return new SourceDocument($"decp:{resource.Id:D}:{hash}", "Ministères économiques et financiers",
            "Données essentielles de la commande publique - fichiers consolidés", resource.Id.ToString("D"),
            target.AbsoluteUri, resource.Filename, clock.GetUtcNow().ToString("O"), resource.PublishedAt,
            resource.Filename, "Licence Ouverte / Open Licence", hash);
    }

    private static bool IsEligibleDownload(Uri url, string filename) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host == "static.data.gouv.fr" && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
        url.AbsolutePath.StartsWith($"/resources/{DatasetSlug}/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith('/' + filename, StringComparison.Ordinal);

    private static List<DecpTitulaire> ReadHolders(JsonElement parent, string locator, bool annual, ref int invalid,
        ref int invalidLegalIdentifiers, ref int excluded)
    {
        var result = new List<DecpTitulaire>();
        foreach (var (item, itemLocator) in ReadItems(parent, "titulaires", "titulaire", locator, annual, ref invalid))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                invalid++;
                continue;
            }

            var type = ReadText(item, "typeIdentifiant");
            var id = ReadText(item, "id");
            if (type is not ("SIREN" or "SIRET"))
            {
                if (annual && type is "TVA" or "HORS-UE" or "RIDET")
                {
                    if (id is null)
                    {
                        invalid++;
                    }
                    else
                    {
                        result.Add(new DecpTitulaire(type, id, false, itemLocator));
                    }
                }
                else
                {
                    excluded++;
                }

                continue;
            }

            if (!IsIdentifier(id, type == "SIREN" ? 9 : 14))
            {
                invalid++;
                continue;
            }

            var identifierValid = IsValidLegalIdentifier(type, id!);
            invalidLegalIdentifiers += identifierValid ? 0 : 1;
            result.Add(new DecpTitulaire(type, id!, identifierValid, itemLocator));
        }

        return result;
    }

    private static List<DecpModification> ReadModifications(JsonElement parent, string locator, bool annual,
        ref int invalid, ref int invalidLegalIdentifiers, ref int excluded)
    {
        var result = new List<DecpModification>();
        foreach (var (item, modificationLocator) in ReadItems(parent, "modifications", "modification", locator, annual,
            ref invalid))
        {
            if (!TryReadInteger(Property(item, "id"), annual, out var number))
            {
                invalid++;
                continue;
            }

            result.Add(new DecpModification(number, ReadDate(item, "dateNotificationModification", ref invalid),
                ReadDate(item, "datePublicationDonneesModification", ref invalid), ReadAmount(item, annual, ref invalid),
                ReadDuration(item, annual, ref invalid), ReadHolders(item, modificationLocator, annual, ref invalid,
                    ref invalidLegalIdentifiers, ref excluded),
                modificationLocator));
        }

        return result;
    }

    private static IEnumerable<(JsonElement Item, string Locator)> ReadItems(JsonElement parent, string name,
        string itemName, string locator, bool annual, ref int invalid)
    {
        var value = Property(parent, name);
        var path = $"{locator}.{name}";
        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray().Select((wrapper, index) => Unwrap(wrapper, $"{path}[{index}]"));
        }

        if (annual && value.ValueKind == JsonValueKind.Object)
        {
            var items = Property(value, itemName);
            if (items.ValueKind == JsonValueKind.Array)
            {
                return items.EnumerateArray().Select((item, index) => (item, $"{path}.{itemName}[{index}]"));
            }

            return [Unwrap(value, path)];
        }

        invalid += IsMissing(value) ? 0 : 1;
        return [];

        (JsonElement, string) Unwrap(JsonElement wrapper, string wrapperPath)
        {
            var item = Property(wrapper, itemName);
            return annual && item.ValueKind == JsonValueKind.Undefined
                ? (wrapper, wrapperPath)
                : (item, $"{wrapperPath}.{itemName}");
        }
    }

    private static DateOnly? ReadDate(JsonElement parent, string name, ref int invalid)
    {
        var value = Property(parent, name);
        if (value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        invalid += IsMissing(value) ? 0 : 1;
        return null;
    }

    private static decimal? ReadAmount(JsonElement parent, bool annual, ref int invalid)
    {
        var value = Property(parent, "montant");
        if ((value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var amount)) ||
            (annual && value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(value.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out amount)))
        {
            return amount;
        }

        invalid += IsMissing(value) ? 0 : 1;
        return null;
    }

    private static int? ReadDuration(JsonElement parent, bool annual, ref int invalid)
    {
        var value = Property(parent, "dureeMois");
        if (TryReadInteger(value, annual, out var duration))
        {
            return duration;
        }

        if (annual && value.ValueKind == JsonValueKind.Number)
        {
            // Legacy editions serialize whole months as fixed-point JSON numbers, for example 12.0.
            var number = value.GetRawText().AsSpan();
            var separator = number.IndexOf('.');
            if (separator > 0 && !number[(separator + 1)..].ContainsAnyExcept('0') &&
                int.TryParse(number[..separator], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out duration))
            {
                return duration;
            }
        }

        invalid += IsMissing(value) ? 0 : 1;
        return null;
    }

    private static bool TryReadInteger(JsonElement value, bool annual, out int number)
    {
        number = default;
        return (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number)) ||
            (annual && value.ValueKind == JsonValueKind.String &&
                int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number));
    }

    private static bool IsIdentifier(string? value, int length) => value?.Length == length &&
        value.All(char.IsAsciiDigit) && value.Any(character => character != '0');

    // INSEE validates both the establishment and its legal unit, with a special rule for La Poste.
    private static bool IsValidLegalIdentifier(string type, string identifier)
    {
        if (type == "SIREN")
        {
            return IsIdentifier(identifier, 9) && IsLuhnValid(identifier);
        }

        if (type != "SIRET" || !IsIdentifier(identifier, 14))
        {
            return false;
        }

        var siren = identifier.AsSpan(0, 9);
        if (siren.SequenceEqual("356000000") && identifier.Sum(digit => digit - '0') % 5 == 0)
        {
            return true;
        }

        return IsLuhnValid(identifier) && IsLuhnValid(siren) && !siren.SequenceEqual("000000000");
    }

    private static bool IsLuhnValid(ReadOnlySpan<char> digits)
    {
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            var doubled = (digits.Length - 1 - index) % 2 == 1;
            var value = doubled ? digit * 2 : digit;
            sum += value > 9 ? value - 9 : value;
        }

        return sum % 10 == 0;
    }

    private static bool IsMissing(JsonElement value) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? ReadText(JsonElement value, string name)
    {
        var property = Property(value, name);
        var text = property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static void Count(string outcome, int count) => Telemetry.Records.Add(count,
        new KeyValuePair<string, object?>("source", Source), new KeyValuePair<string, object?>("outcome", outcome));

    [GeneratedRegex(@"[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}|(?:\+33\s*|\b0)[1-9](?:[ .-]\d{2}){4}\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ContactDetails();

    private sealed class MarketReader(bool annual)
    {
        private byte[] buffer = new byte[BufferBytes];
        private int start;
        private int end;
        private bool eof;
        private bool hasMarches;
        private bool inMarches;
        private bool hasMarketArray;
        private bool inMarketArray;
        private JsonReaderState state;

        private int ArrayDepth => annual ? 1 : 2;
        public string MarketPath => annual ? "$.marches" : "$.marches.marche";
        public string? RecordHash { get; private set; }

        public async ValueTask<JsonDocument?> ReadAsync(Stream stream, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (Scan() is { } item)
                {
                    return item;
                }

                if (eof)
                {
                    return hasMarketArray ? null : throw new InvalidDataException($"Le fichier DECP ne contient pas {MarketPath}.");
                }

                if (start > 0)
                {
                    buffer.AsSpan(start, end - start).CopyTo(buffer);
                    end -= start;
                    start = 0;
                }

                if (end == buffer.Length)
                {
                    if (buffer.Length == MaxRecordBytes)
                    {
                        throw new InvalidDataException("Un élément DECP dépasse la taille maximale de lecture.");
                    }

                    Array.Resize(ref buffer, buffer.Length * 2);
                }

                var read = await stream.ReadAsync(buffer.AsMemory(end), token);
                end += read;
                eof = read == 0;
            }
        }

        private JsonDocument? Scan()
        {
            var bytes = buffer.AsSpan(start, end - start);
            var reader = new Utf8JsonReader(bytes, eof, state);
            while (true)
            {
                var previous = reader;
                if (!reader.Read())
                {
                    Advance(reader);
                    return null;
                }

                if (inMarketArray && reader.CurrentDepth == ArrayDepth + 1 && reader.TokenType != JsonTokenType.EndArray)
                {
                    var itemStart = (int)reader.TokenStartIndex;
                    if (!JsonDocument.TryParseValue(ref reader, out var item))
                    {
                        Advance(previous);
                        return null;
                    }

                    RecordHash = Convert.ToHexStringLower(SHA256.HashData(bytes[itemStart..(int)reader.BytesConsumed]));
                    Advance(reader);
                    return item;
                }

                UpdatePath(reader);
            }
        }

        private void UpdatePath(Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.CurrentDepth == 1 && reader.ValueTextEquals("marches"u8))
                {
                    if (hasMarches)
                    {
                        throw new InvalidDataException("Le conteneur DECP $.marches est dupliqué.");
                    }

                    hasMarches = true;
                    if (annual)
                    {
                        hasMarketArray = inMarketArray = true;
                    }
                    else
                    {
                        inMarches = true;
                    }
                }
                else if (inMarches && reader.CurrentDepth == 2 && reader.ValueTextEquals("marche"u8))
                {
                    if (hasMarketArray)
                    {
                        throw new InvalidDataException("Le tableau DECP $.marches.marche est dupliqué.");
                    }

                    hasMarketArray = inMarketArray = true;
                }

                return;
            }

            if (inMarches && reader.CurrentDepth == 1)
            {
                inMarches = reader.TokenType == JsonTokenType.StartObject;
            }

            if (inMarketArray && reader.CurrentDepth == ArrayDepth)
            {
                if (reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.EndArray))
                {
                    throw new InvalidDataException($"La valeur DECP {MarketPath} doit être un tableau.");
                }

                inMarketArray = reader.TokenType == JsonTokenType.StartArray;
            }
        }

        private void Advance(Utf8JsonReader reader)
        {
            start += (int)reader.BytesConsumed;
            state = reader.CurrentState;
        }
    }
}
