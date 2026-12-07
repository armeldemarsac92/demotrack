using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace Demotrack.Ingestion;

internal sealed record HatvpMunicipalReferences(IReadOnlyDictionary<string, HatvpMunicipalArchived> Archive,
    IReadOnlyDictionary<string, HatvpMunicipalGeography> Geography);

internal sealed record HatvpMunicipalArchived(string Name, string Siren, BiographyOrganizationEvidence Evidence);
internal sealed record HatvpMunicipalGeography(string Name, BiographyOrganizationEvidence Evidence);
internal sealed record HatvpMunicipalCurrent(string Name, string Siren, BiographyOrganizationEvidence Evidence);

internal sealed partial class HatvpMunicipalRegistryConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "hatvp-municipal-registry";
    public static readonly DateOnly ArchiveDate = new(2025, 3, 12);
    public static readonly DateOnly GeographyDate = new(2026, 1, 1);

    private const string ArchiveFilename = "correspondance-code-commune-siren.csv";
    private const string ArchiveUrl =
        "https://static.data.gouv.fr/resources/base-nationale-sur-les-intercommunalites/20250312-083024/" + ArchiveFilename;
    private const string GeographyFilename = "v_commune_2026.csv";
    private const string GeographyUrl = "https://www.insee.fr/fr/statistiques/fichier/8740222/" + GeographyFilename;
    private const string CurrentUrlPrefix = "https://www.banatic.interieur.gouv.fr/consultation/api/fiche/commune/";
    private const string Dgcl = "Direction générale des collectivités locales";
    private const string Banatic = "Base nationale sur les intercommunalités (BANATIC)";
    private const string OpenLicense = "Licence Ouverte 2.0";
    private const int MinimumCommunes = 34_000;
    private const int MinimumGeographyRows = 37_000;

    public async Task<HatvpMunicipalReferences> ReadReferencesAsync(CancellationToken token)
    {
        using var client = clients.CreateClient(Source);
        var archiveTask = ReadBodyAsync(client, ArchiveUrl, 2 * 1024 * 1024, token);
        var geographyTask = ReadBodyAsync(client, GeographyUrl, 8 * 1024 * 1024, token);
        await Task.WhenAll(archiveTask, geographyTask);

        var archive = await archiveTask;
        var geography = await geographyTask;
        var collectedAt = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        var archiveDate = IsoDate(ArchiveDate);
        var geographyDate = IsoDate(GeographyDate);
        var archiveHash = Fingerprint(archive);
        var geographyHash = Fingerprint(geography);
        var archiveDocument = new SourceDocument($"dgcl-communes:{archiveHash}", Dgcl, Banatic, archiveDate, ArchiveUrl,
            "Correspondance entre codes INSEE des communes et SIREN", collectedAt, archiveDate, ArchiveFilename,
            OpenLicense, archiveHash);
        var geographyDocument = new SourceDocument($"insee-communes:{geographyHash}", "Insee", "Code officiel géographique",
            geographyDate, GeographyUrl, "Communes au 1er janvier 2026", collectedAt, null, GeographyFilename,
            OpenLicense, geographyHash);

        return new HatvpMunicipalReferences(ParseArchive(archive, archiveDocument, token), ParseGeography(geography, geographyDocument, token));
    }

    public async Task<HatvpMunicipalCurrent?> ReadCurrentAsync(string code, CancellationToken token)
    {
        if (!CommuneCode().IsMatch(code))
            throw new ArgumentException("Le code INSEE de la commune est invalide.", nameof(code));

        var url = CurrentUrlPrefix + code;
        using var client = clients.CreateClient(Source);
        var body = await ReadBodyAsync(client, url, 128 * 1024, token);
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("data", out var data))
            throw new InvalidDataException("La réponse BANATIC ne contient pas le champ data.");
        if (data.ValueKind == JsonValueKind.Null)
            return null;

        if (data.ValueKind != JsonValueKind.Object || StringProperty(data, "codeINSEE") != code ||
            StringProperty(data, "siren") is not { } siren || !EntrepriseConnector.IsSiren(siren) ||
            StringProperty(data, "libelle") is not { } name || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("La réponse BANATIC ne fournit pas l’identification attendue de la commune.");

        var collectedAt = clock.GetUtcNow();
        var hash = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { codeINSEE = code, siren, libelle = name }));
        var document = new SourceDocument($"banatic-commune:{code}:{hash}", Dgcl, Banatic, code, url,
            $"Fiche communale — {name}", collectedAt.ToString("O", CultureInfo.InvariantCulture), null, "", OpenLicense, hash);
        return new HatvpMunicipalCurrent(name, siren,
            new BiographyOrganizationEvidence(document, $"$.data (codeINSEE={code}, siren, libelle)", "municipal-current",
                ObservedOrganizationOn: IsoDate(DateOnly.FromDateTime(collectedAt.UtcDateTime))));
    }

    private static IReadOnlyDictionary<string, HatvpMunicipalArchived> ParseArchive(
        byte[] body, SourceDocument document, CancellationToken token)
    {
        var entries = new Dictionary<string, HatvpMunicipalArchived>(StringComparer.Ordinal);
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        foreach (var (line, values) in ReadRows(body, encoding, ";",
            ["Code INSEE de la commune", "Siren", "Nom de la commune"], token))
        {
            var code = values[0];
            var siren = values[1];
            var name = values[2];
            if (!CommuneCode().IsMatch(code) || !EntrepriseConnector.IsSiren(siren) || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException($"La correspondance DGCL est invalide à la ligne {line}.");

            var evidence = new BiographyOrganizationEvidence(document, RowLocator(line, code), "municipal-archive",
                ObservedOrganizationOn: document.ExternalId);
            if (!entries.TryAdd(code, new HatvpMunicipalArchived(name, siren, evidence)))
                throw new InvalidDataException($"La correspondance DGCL contient un code INSEE en double à la ligne {line}.");
        }

        if (entries.Count < MinimumCommunes)
            throw new InvalidDataException("La correspondance DGCL contient trop peu de communes.");
        return entries;
    }

    private static IReadOnlyDictionary<string, HatvpMunicipalGeography> ParseGeography(
        byte[] body, SourceDocument document, CancellationToken token)
    {
        var seenCodes = new HashSet<string>(StringComparer.Ordinal);
        var entries = new Dictionary<string, HatvpMunicipalGeography>(StringComparer.Ordinal);
        var rowCount = 0;
        foreach (var (line, values) in ReadRows(body, new UTF8Encoding(true, true), ",", ["TYPECOM", "COM", "LIBELLE"], token))
        {
            rowCount++;
            var type = values[0];
            var code = values[1];
            var name = values[2];
            if (!CommuneCode().IsMatch(code) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException($"Le Code officiel géographique est invalide à la ligne {line}.");

            if (!seenCodes.Add(code))
            {
                entries.Remove(code);
                continue;
            }

            if (type == "COM")
                entries.Add(code, new HatvpMunicipalGeography(name,
                    new BiographyOrganizationEvidence(document, RowLocator(line, code), "municipal-geography")));
        }

        if (rowCount < MinimumGeographyRows || entries.Count < MinimumCommunes)
            throw new InvalidDataException("Le Code officiel géographique contient trop peu de communes autonomes.");
        return entries;
    }

    private static IEnumerable<(long Line, string[] Values)> ReadRows(
        byte[] body, Encoding encoding, string delimiter, string[] requiredColumns, CancellationToken token)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var parser = new TextFieldParser(stream, encoding, detectEncoding: false)
        {
            Delimiters = [delimiter],
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        var header = parser.ReadFields() ?? [];
        if (header.Length > 0)
            header[0] = header[0].TrimStart('\ufeff');
        var columns = requiredColumns.Select(column => Array.IndexOf(header, column)).ToArray();
        if (columns.Contains(-1) || header.Distinct(StringComparer.Ordinal).Count() != header.Length)
            throw new InvalidDataException("Les colonnes d’identification du fichier des communes ont changé.");

        while (!parser.EndOfData)
        {
            token.ThrowIfCancellationRequested();
            var line = parser.LineNumber;
            var values = parser.ReadFields();
            if (values is null || values.Length != header.Length)
                throw new InvalidDataException($"Le fichier des communes contient une ligne incomplète à la ligne {line}.");
            yield return (line, columns.Select(column => values[column]).ToArray());
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpClient client, string url, int maxBytes, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.OK || length is 0 || length > maxBytes ||
                response.RequestMessage?.RequestUri is { } address && address.AbsoluteUri != url)
                throw new InvalidDataException("La réponse du registre des communes est incomplète ou inattendue.");

            await response.Content.LoadIntoBufferAsync(maxBytes, timeout.Token);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (body.Length == 0 || body.Length > maxBytes || length is { } expected && expected != body.Length)
                throw new InvalidDataException("La taille reçue du registre des communes est inattendue.");
            return body;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Le registre des communes n’a pas répondu dans le délai imparti.");
        }
    }

    private static string? StringProperty(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string RowLocator(long line, string code) => FormattableString.Invariant($"csv:row:{line}:insee:{code}");
    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Fingerprint(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));

    [GeneratedRegex(@"\A(?:[0-9]{2}|2[AB])[0-9]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommuneCode();
}
