using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace Demotrack.Canonical;

internal sealed class RneRegionalCouncillorObservations(IHttpClientFactory clients, TimeProvider clock) : ISourceConnector
{
    public const string Source = "rne-regional-councillors";
    private const string ResourceId = "430e13f9-834b-4411-a1a8-da0b4b6e715c";
    private const string ResourceUrl = "https://www.data.gouv.fr/api/1/datasets/r/" + ResourceId;
    private const string DatasetUrl =
        "https://www.data.gouv.fr/datasets/repertoire-national-des-elus-1?resource_id=" + ResourceId;
    private const int MaximumBytes = 1024 * 1024;
    private const int MaximumRows = 10_000;

    private static readonly string[] RequiredColumns =
    [
        "Code de la région", "Libellé de la région", "Code de la section départementale",
        "Nom de l'élu", "Prénom de l'élu", "Date de début du mandat",
        "Libellé de la fonction", "Date de début de la fonction"
    ];

    public string SourceKey => Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var (body, providerUpdatedAt) = await DownloadAsync(client, timeout.Token);

        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var collectedAt = clock.GetUtcNow();
        var observedOn = DateOnly.FromDateTime(collectedAt.UtcDateTime);
        var observations = new List<Observation>();
        var councils = new Dictionary<string, string>(StringComparer.Ordinal);
        var personOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var rowCount = 0;

        using var stream = new MemoryStream(body, writable: false);
        using var parser = new TextFieldParser(stream, new UTF8Encoding(false, true), detectEncoding: false)
        {
            Delimiters = [";"],
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        var header = parser.ReadFields() ?? [];
        if (header.Length > 0)
            header[0] = header[0].TrimStart('\ufeff');
        var columns = RequiredColumns.Select(column => Array.IndexOf(header, column)).ToArray();
        if (columns.Contains(-1) || header.Distinct(StringComparer.Ordinal).Count() != header.Length)
            throw new InvalidDataException("Les colonnes du fichier RNE des conseillers régionaux ont changé.");

        while (!parser.EndOfData)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++rowCount > MaximumRows)
                throw new InvalidDataException("Le fichier RNE des conseillers régionaux dépasse la limite de collecte.");

            var line = parser.LineNumber;
            var fields = parser.ReadFields();
            if (fields is null || fields.Length != header.Length)
                throw InvalidRow(line);
            var code = fields[columns[0]];
            var region = fields[columns[1]].Trim();
            var section = fields[columns[2]].Trim();
            var familyName = fields[columns[3]].Trim();
            var givenName = fields[columns[4]].Trim();
            var mandateRaw = fields[columns[5]];
            var function = fields[columns[6]].Trim();
            var functionRaw = fields[columns[7]];
            if (code.Length != 2 || !code.All(char.IsAsciiDigit) ||
                !ValidLabel(region) || !ValidLabel(section) || !ValidLabel(familyName) || !ValidLabel(givenName) ||
                !TryDate(mandateRaw, out var mandateStart) ||
                (function.Length == 0 ? functionRaw.Length != 0 : !ValidLabel(function)))
            {
                throw InvalidRow(line);
            }

            DateOnly? functionStart = null;
            if (functionRaw.Length != 0)
            {
                if (!TryDate(functionRaw, out var parsedFunctionStart))
                    throw InvalidRow(line);
                functionStart = parsedFunctionStart;
            }

            var councilKey = $"{Source}:org:{code}";
            var locator = FormattableString.Invariant($"csv:row:{line}");
            var evidence = new ObservationEvidence(councilKey, locator, "official_record", observedOn, [DatasetUrl]);
            if (councils.TryAdd(code, region))
            {
                observations.Add(new OrganizationObservation(evidence, councilKey, $"Conseil régional ({region})",
                    "regional_council", "public", null, [], [$"insee:region:{code}"]));
            }
            else if (councils[code] != region)
            {
                throw InvalidRow(line);
            }

            var identity = string.Join('\0', code, section.ToUpperInvariant(), IdentityName(familyName),
                IdentityName(givenName), mandateRaw);
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            // The export has no person identifier. Identical professional fields still describe separate rows.
            var occurrence = personOccurrences.GetValueOrDefault(fingerprint) + 1;
            personOccurrences[fingerprint] = occurrence;
            var rowId = occurrence == 1 ? fingerprint : FormattableString.Invariant($"{fingerprint}:{occurrence}");
            var personKey = $"{Source}:person:{rowId}";
            observations.Add(new PersonObservation(RowEvidence(personKey, "person"), personKey, givenName, familyName));
            observations.Add(new PositionObservation(RowEvidence(personKey + ":mandate", "mandate"),
                personKey, councilKey, "Conseiller régional", "elected_mandate", "observed_current", mandateStart,
                EffectiveFromPrecision: "day", EffectiveFromRaw: mandateRaw,
                AffiliationIdentityRole: AffiliationIdentityRole.Reference));

            if (function.Length > 0)
            {
                observations.Add(new PositionObservation(RowEvidence(personKey + ":executive", "executive"),
                    personKey, councilKey, function, "documented_position", "observed_current", functionStart,
                    EffectiveFromPrecision: functionStart.HasValue ? "day" : null,
                    EffectiveFromRaw: functionStart.HasValue ? functionRaw : null));
            }

            // Withdrawals must remain stable when indistinguishable rows change order.
            ObservationEvidence RowEvidence(string externalId, string kind) => evidence with
            {
                ExternalId = externalId,
                SourceRecordId = fingerprint,
                WithdrawalKeys = [new ObservationWithdrawalKey("observation", $"{Source}:row:{fingerprint}:{kind}", CarryForward: true)]
            };
        }

        if (rowCount == 0)
            throw new InvalidDataException("Le fichier RNE des conseillers régionaux est vide.");

        return new ObservationSnapshot(Source,
            new ObservationDocument(ResourceId, "csv-export-v1", "Ministère de l’Intérieur",
                "Répertoire national des élus — Conseillers régionaux", DatasetUrl, "Licence Ouverte 2.0",
                collectedAt, null, Convert.ToHexStringLower(SHA256.HashData(body)), providerUpdatedAt),
            observations, rowCount, 0,
            new Dictionary<string, int> { ["person"] = 1, ["organization"] = 1, ["position"] = 1 });
    }

    private static async Task<(byte[] Body, DateTimeOffset? ProviderUpdatedAt)> DownloadAsync(
        HttpClient client, CancellationToken token)
    {
        using var resource = await client.GetAsync(ResourceUrl, HttpCompletionOption.ResponseHeadersRead, token);
        if (resource.StatusCode == HttpStatusCode.OK)
            return await ReadBodyAsync(resource, token);

        if (resource.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
            resource.Headers.Location is not { IsAbsoluteUri: true } target ||
            target.Scheme != Uri.UriSchemeHttps || target.Host != "static.data.gouv.fr" ||
            !target.IsDefaultPort || target.UserInfo.Length != 0)
        {
            throw new InvalidDataException("La redirection du fichier RNE des conseillers régionaux est inattendue.");
        }

        using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
        return await ReadBodyAsync(response, token);
    }

    private static async Task<(byte[] Body, DateTimeOffset? ProviderUpdatedAt)> ReadBodyAsync(
        HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || length is 0 or > MaximumBytes)
            throw new InvalidDataException("La taille du fichier RNE des conseillers régionaux est inattendue.");

        await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
        var body = await response.Content.ReadAsByteArrayAsync(token);
        if (body.Length == 0 || length is { } expected && body.Length != expected)
            throw new InvalidDataException("Le fichier RNE des conseillers régionaux est incomplet.");

        return (body, response.Content.Headers.LastModified);
    }

    private static bool ValidLabel(string text) => text.Length > 0 && !text.Any(char.IsControl);

    private static string IdentityName(string text) => text.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static InvalidDataException InvalidRow(long line) =>
        new(FormattableString.Invariant($"Le fichier RNE des conseillers régionaux contient une ligne invalide à la ligne {line}."));
}
