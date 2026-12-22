using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class RneRegionalCouncillorObservations(IHttpClientFactory clients, TimeProvider clock) : ISnapshotReader
{
    public const string Source = "rne-regional-councillors";
    private const string ResourceId = "430e13f9-834b-4411-a1a8-da0b4b6e715c";
    private const string DatasetUrl =
        "https://www.data.gouv.fr/datasets/repertoire-national-des-elus-1?resource_id=" + ResourceId;
    private const int MaximumRows = 10_000;
    private const string BirthDateColumn = "Date de naissance";

    private static readonly string[] RequiredColumns =
    [
        "Code de la région", "Libellé de la région", "Code de la section départementale",
        "Nom de l'élu", "Prénom de l'élu", "Date de début du mandat",
        "Libellé de la fonction", "Date de début de la fonction"
    ];

    public const string MappingVersion = "csv-export-v3";

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        var (body, providerUpdatedAt) = await DataGouvCsvResource.DownloadAsync(
            client, ResourceId, "RNE des conseillers régionaux", cancellationToken);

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
        var birthDateColumn = Array.IndexOf(header, BirthDateColumn);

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
                (mandateRaw.Length != 0 && !TryDate(mandateRaw, out _)) ||
                (function.Length == 0 ? functionRaw.Length != 0 : !ValidLabel(function)))
            {
                throw InvalidRow(line);
            }

            DateOnly? mandateStart = mandateRaw.Length == 0 ? null : DateOnly.ParseExact(mandateRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateOnly? functionStart = null;
            if (functionRaw.Length != 0)
            {
                if (!TryDate(functionRaw, out var parsedFunctionStart))
                    throw InvalidRow(line);
                functionStart = parsedFunctionStart;
            }

            var councilKey = $"{Source}:org:{code}";
            var locator = FormattableString.Invariant($"csv:row:{line}");
            PersonBirthDate? birthDate = birthDateColumn >= 0 && TryDate(fields[birthDateColumn], out var parsedBirthDate)
                ? new(parsedBirthDate, "day", $"{locator}:{BirthDateColumn}")
                : null;
            var evidence = new ObservationEvidence(councilKey, locator, "official_record", observedOn, [DatasetUrl]);
            if (councils.TryAdd(code, region))
            {
                observations.Add(new OrganizationObservation(evidence, councilKey, $"Conseil régional ({region})",
                    "regional_council", "public", null, [], [$"insee:region:{code}"], RegistryAuthority: true)
                {
                    IdentifierOrigin = CouncilOrigin(code)
                });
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
            observations.Add(new PersonObservation(RowEvidence(personKey, "person"), personKey, givenName, familyName,
                BirthDate: birthDate)
            {
                BirthOrigin = birthDate is null ? null : BirthOrigin(rowId)
            });
            observations.Add(new PositionObservation(RowEvidence(personKey + ":mandate", "mandate"),
                personKey, councilKey, "Conseiller régional", "elected_mandate", mandateStart > observedOn ? "planned" : "observed_current", mandateStart,
                EffectiveFromPrecision: mandateStart.HasValue ? "day" : null, EffectiveFromRaw: mandateStart.HasValue ? mandateRaw : null,
                Mandate: mandateStart <= observedOn ? new(MandateBasis.Register, "regional_councillor", [$"insee:region:{code}"]) : null));

            if (function.Length > 0)
            {
                observations.Add(new PositionObservation(RowEvidence(personKey + ":executive", "executive"),
                    personKey, councilKey, function, "documented_position", functionStart > observedOn ? "planned" : "observed_current", functionStart,
                    EffectiveFromPrecision: functionStart.HasValue ? "day" : null,
                    EffectiveFromRaw: functionStart.HasValue ? functionRaw : null));
            }

            // Withdrawals must remain stable when indistinguishable rows change order.
            ObservationEvidence RowEvidence(string externalId, string kind) => evidence with
            {
                ExternalId = externalId,
                SourceRecordId = fingerprint,
                WithdrawalAliases = [$"{Source}:row:{fingerprint}:{kind}"],
                CarryWithdrawal = $"{Source}:row:{fingerprint}:{kind}"
            };
        }

        if (rowCount == 0)
            throw new InvalidDataException("Le fichier RNE des conseillers régionaux est vide.");

        var digest = Convert.ToHexStringLower(SHA256.HashData(body));
        return new ObservationSnapshot(Source,
            new ObservationDocument(ResourceId, MappingVersion, "Ministère de l’Intérieur",
                "Répertoire national des élus — Conseillers régionaux", DatasetUrl, "Licence Ouverte 2.0",
                collectedAt, null, digest, providerUpdatedAt)
            { PublicKey = $"{Source}:{digest}" },
            observations, rowCount, 0,
            new Dictionary<string, int> { ["person"] = 1, ["organization"] = 1, ["elected_mandate"] = 1 })
        { TrackDocumentCorrections = true, RetainPositionHistory = true };
    }

    // A row attests the value in this register. Its key is not a permanent
    // person identifier and contains no part of the private date.
    private static AttestationOrigin CouncilOrigin(string code) => new("rne", "region:" + code, IsOriginal: true);

    internal static RecoveredOrganizationIdentifier? RestoreCouncil(RecordedOrganizationIdentifier row)
    {
        if (row.Url != DatasetUrl || row.DocumentKey != ResourceId || row.OrganizationKind != "regional_council"
            || row.AssertionKind != "official_record" || !row.RegistryAuthority || row.Scope.Length != 0
            || !row.Locator.StartsWith("csv:row:", StringComparison.Ordinal)
            || row.RegistryIdentifiers is not [string identifier] || !identifier.StartsWith("insee:region:", StringComparison.Ordinal))
            return null;

        var code = identifier["insee:region:".Length..];
        return code.Length == 2 && code.All(char.IsAsciiDigit) && row.Entity == $"{Source}:org:{code}" && row.ExternalId == row.Entity
            ? new(CouncilOrigin(code)) : null;
    }

    private static AttestationOrigin BirthOrigin(string rowId) => new("rne", rowId, IsOriginal: true);

    internal static AttestationOrigin? RestoreBirthOrigin(RecordedBirth record)
    {
        const string prefix = Source + ":person:";
        if (record.Url != DatasetUrl || record.DocumentKey != ResourceId || record.Authority is not null
            || !record.ExternalId.StartsWith(prefix, StringComparison.Ordinal)
            || !record.Locator.StartsWith("csv:row:", StringComparison.Ordinal)
            || record.BirthLocator != $"{record.Locator}:{BirthDateColumn}")
            return null;
        var id = record.ExternalId[prefix.Length..];
        var key = id.Split(':');
        return key[0].Length == 64 && key[0].All(char.IsAsciiHexDigitLower)
            && (key.Length == 1 || (key.Length == 2 && int.TryParse(key[1], out var occurrence) && occurrence > 1))
            ? BirthOrigin(id) : null;
    }

    private static bool ValidLabel(string text) => text.Length > 0 && !text.Any(char.IsControl);

    private static string IdentityName(string text) => text.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static InvalidDataException InvalidRow(long line) =>
        new(FormattableString.Invariant($"Le fichier RNE des conseillers régionaux contient une ligne invalide à la ligne {line}."));
}
