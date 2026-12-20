using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class MorbihanEnergiesCommitteeObservations(IHttpClientFactory clients, TimeProvider clock) : ISnapshotReader
{
    public const string Source = "morbihan-energies-committee";
    private const string ResourceId = "8a7c07bc-e811-4e09-8ce8-c5dfb651ad2e";
    private const string DatasetUrl =
        "https://www.data.gouv.fr/datasets/composition-de-lassemblee-deliberante-de-morbihan-energies?resource_id=" + ResourceId;
    private const string BanaticUrl =
        "https://www.banatic.interieur.gouv.fr/intercommunalite/255601106-syndicat-departemental-d-energies-du-morbihan--sdem";
    private const string OrganizationName = "Morbihan énergies";
    private const string OrganizationSiren = "255601106";
    private const string OrganizationKey = Source + ":org:" + OrganizationSiren;
    private const string CommitteeName = "Comité syndical";
    private const int MaximumRows = 10_000;

    private static readonly string[] RequiredColumns =
    [
        "COLL_NOM", "COLL_RATTACHEMENT_NOM", "MEMBRE_NOM", "MEMBRE_PRENOM",
        "TYPE_ORGANE", "DATE_DEBUT_MANDAT", "DATE_FIN_MANDAT", "FONCTION", "DATE_DEBUT_FONCTION", "DATE_FIN_FONCTION"
    ];

    private static readonly string[] DateFormats = ["dd/MM/yyyy", "yyyy-MM-dd"];

    public const string MappingVersion = "csv-export-v3";

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        var (body, providerUpdatedAt) = await DataGouvCsvResource.DownloadAsync(
            client, ResourceId, "du comité syndical de Morbihan énergies", cancellationToken);

        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var collectedAt = clock.GetUtcNow();
        try
        {
            return ReadCsv(body, collectedAt, providerUpdatedAt, cancellationToken);
        }
        catch (MalformedLineException exception)
        {
            throw InvalidRow(exception.LineNumber);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Le fichier du comité syndical de Morbihan énergies ne contient pas du texte UTF-8 valide.");
        }
    }

    private static ObservationSnapshot ReadCsv(byte[] body, DateTimeOffset collectedAt, DateTimeOffset? providerUpdatedAt,
        CancellationToken cancellationToken)
    {
        var observedOn = DateOnly.FromDateTime(collectedAt.UtcDateTime);
        var organizationEvidence = new ObservationEvidence(OrganizationKey, "Notice du jeu de données", "official_record",
            observedOn, [DatasetUrl, BanaticUrl]);
        var observations = new List<Observation>
        {
            new OrganizationObservation(organizationEvidence, OrganizationKey, OrganizationName,
                "public_syndicate", "public", "Syndicat mixte fermé", [], [$"siren:{OrganizationSiren}"], Acronym: "SDEM")
        };
        var memberMandates = new HashSet<string>(StringComparer.Ordinal);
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
            throw new InvalidDataException("Les colonnes du fichier du comité syndical de Morbihan énergies ont changé.");

        while (!parser.EndOfData)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++rowCount > MaximumRows)
                throw new InvalidDataException("Le fichier du comité syndical de Morbihan énergies dépasse la limite de collecte.");

            var line = parser.LineNumber;
            var fields = parser.ReadFields();
            if (fields is null || fields.Length != header.Length)
                throw InvalidRow(line);

            var organization = fields[columns[0]].Trim();
            var attachedOrganization = fields[columns[1]].Trim();
            var familyName = fields[columns[2]].Trim();
            var givenName = fields[columns[3]].Trim();
            var bodyName = fields[columns[4]].Trim();
            var mandateStartRaw = fields[columns[5]].Trim();
            var mandateEndRaw = fields[columns[6]].Trim();
            var title = fields[columns[7]].Trim();
            var functionStartRaw = fields[columns[8]].Trim();
            var functionEndRaw = fields[columns[9]].Trim();
            if (!organization.Equals(OrganizationName, StringComparison.OrdinalIgnoreCase) ||
                !bodyName.Equals(CommitteeName, StringComparison.OrdinalIgnoreCase) ||
                !ValidLabel(attachedOrganization) || !ValidLabel(familyName) || !ValidLabel(givenName) || !ValidLabel(title) ||
                !TryDate(mandateStartRaw, out var mandateStart) || !TryOptionalDate(mandateEndRaw, out var mandateEnd) ||
                !TryDate(functionStartRaw, out var functionStart) || !TryOptionalDate(functionEndRaw, out var functionEnd) ||
                mandateEnd < mandateStart || functionEnd < functionStart ||
                functionStart < mandateStart || functionStart > mandateEnd || functionEnd > mandateEnd)
            {
                throw InvalidRow(line);
            }

            var rowIdentity = string.Join('\0', Source, IdentityLabel(familyName), IdentityLabel(givenName),
                IdentityLabel(attachedOrganization), mandateStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rowIdentity)));
            // The CSV has no identifier to distinguish two rows of the same mandate.
            if (!memberMandates.Add(fingerprint))
                throw new InvalidDataException(FormattableString.Invariant(
                    $"Le fichier du comité syndical de Morbihan énergies contient un mandat ambigu à la ligne {line}."));

            var personKey = $"{Source}:person:{fingerprint}";
            var positionKey = personKey + ":position";
            var locator = FormattableString.Invariant($"csv:row:{line}");

            observations.Add(new PersonObservation(Evidence(personKey, "person"), personKey, givenName, familyName));
            var status = functionEnd < observedOn || mandateEnd < observedOn ? "ended" :
                functionStart > observedOn ? "planned" :
                functionEnd is null && mandateEnd is null ? "observed_current" : "unknown";
            observations.Add(new PositionObservation(Evidence(positionKey, "position"), personKey, OrganizationKey,
                title, "documented_position", status, functionStart, functionEnd,
                EffectiveFromPrecision: "day", EffectiveToPrecision: functionEnd.HasValue ? "day" : null,
                EffectiveFromRaw: functionStartRaw, EffectiveToRaw: functionEnd.HasValue ? functionEndRaw : null,
                MandatePeriod: new(mandateStart, mandateEnd, mandateStartRaw, mandateEnd.HasValue ? mandateEndRaw : null,
                    "day", mandateEnd.HasValue ? "day" : null, $"{locator}:DATE_DEBUT_MANDAT", $"{locator}:DATE_FIN_MANDAT"),
                FunctionStartLocator: $"{locator}:DATE_DEBUT_FONCTION", FunctionEndLocator: $"{locator}:DATE_FIN_FONCTION"));

            ObservationEvidence Evidence(string id, string kind) => new(id, locator, "official_record", observedOn,
                [DatasetUrl], SourceRecordId: fingerprint,
                WithdrawalAliases: [$"{Source}:row:{fingerprint}:{kind}"],
                CarryWithdrawal: $"{Source}:row:{fingerprint}:{kind}");
        }

        if (rowCount == 0)
            throw new InvalidDataException("Le fichier du comité syndical de Morbihan énergies est vide.");

        var digest = Convert.ToHexStringLower(SHA256.HashData(body));
        return new ObservationSnapshot(Source,
            new ObservationDocument(ResourceId, MappingVersion, OrganizationName,
                "Composition de l’assemblée délibérante de Morbihan énergies", DatasetUrl, "Licence Ouverte 2.0",
                collectedAt, null, digest, providerUpdatedAt)
            { PublicKey = $"{Source}:{digest}" },
            observations, rowCount, 0,
            new Dictionary<string, int> { ["person"] = 1, ["organization"] = 1, ["position"] = 1 })
        { TrackDocumentCorrections = true, RetainPositionHistory = true };
    }

    private static bool ValidLabel(string text) => text.Length > 0 && !text.Any(char.IsControl);

    private static string IdentityLabel(string text) => text.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryOptionalDate(string value, out DateOnly? date)
    {
        date = null;
        if (value.Length == 0)
            return true;
        if (!TryDate(value, out var parsed))
            return false;
        date = parsed;
        return true;
    }

    private static InvalidDataException InvalidRow(long line) =>
        new(FormattableString.Invariant($"Le fichier du comité syndical de Morbihan énergies contient une ligne invalide à la ligne {line}."));
}
