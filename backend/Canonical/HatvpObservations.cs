using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class HatvpObservations(HatvpConnector connector) : ISourceConnector
{
    private const string StructuredMappingVersion = "4";
    internal const string ApprovedDocumentVersionPrefix = "declarations.xml:v5:";

    public string SourceKey => HatvpConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken);
        return BuildSnapshot(snapshot, cancellationToken);
    }

    internal static ObservationSnapshot BuildSnapshot(HatvpSnapshot snapshot, CancellationToken token,
        IReadOnlyDictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>? readings = null,
        string? readingFingerprint = null, string? approvedExportSha256 = null)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        if (snapshot.Rejected > snapshot.Received / 20)
        {
            throw new InvalidDataException("L’export HATVP contient trop de déclarations d’intérêts invalides.");
        }

        var document = snapshot.Document;
        var hasApprovedRoleReadings = readings is { Count: > 0 };
        if (hasApprovedRoleReadings)
        {
            if (readingFingerprint is not { Length: 64 } || !readingFingerprint.All(char.IsAsciiHexDigitLower))
                throw new ArgumentException("L’empreinte des lectures HATVP doit être un SHA-256 en hexadécimal minuscule.",
                    nameof(readingFingerprint));
            ArgumentException.ThrowIfNullOrWhiteSpace(approvedExportSha256);
            if (!string.Equals(approvedExportSha256, document.Sha256, StringComparison.Ordinal))
                throw new ArgumentException("Les lectures HATVP doivent porter sur cet export exact.", nameof(approvedExportSha256));

            readings = new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>(readings!, StringComparer.Ordinal);
        }

        var observations = new List<Observation>(snapshot.Declarations.Count * 2);
        var activityLocators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in snapshot.Declarations)
        {
            token.ThrowIfCancellationRequested();
            foreach (var source in declaration.Activities)
            {
                if (!activityLocators.Add(source.Locator))
                    throw new ArgumentException("Un localisateur d’activité HATVP est présent plusieurs fois.", nameof(snapshot));
            }
            AppendDeclaration(declaration, observations, readings);
        }

        if (hasApprovedRoleReadings && !readings!.Keys.All(activityLocators.Contains))
            throw new ArgumentException("Les lectures HATVP doivent viser des activités présentes dans l’export.", nameof(readings));

        var version = hasApprovedRoleReadings ? ApprovedDocumentVersionPrefix + readingFingerprint
            : $"{document.Filename}:v{StructuredMappingVersion}";
        return new ObservationSnapshot(HatvpConnector.Source,
            new ObservationDocument(document.ExternalId, version, document.Producer, document.Title,
                document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
                PublishedOn: null, document.Sha256, snapshot.ExportLastModified?.ToUniversalTime()),
            observations, snapshot.Received, snapshot.Rejected, new Dictionary<string, int> { ["declaration"] = 1_000 });
    }

    private static void AppendDeclaration(HatvpDeclaration declaration, List<Observation> observations,
        IReadOnlyDictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>? readings)
    {
        var mapped = HatvpDeclarationMapping.Map(declaration, readings);
        var tupleKey = new ObservationWithdrawalKey("document", $"hatvp:parliament-tuple:{mapped.ExternalId}:{mapped.Version}");
        ObservationWithdrawalKey[] declarationKeys =
        [
            new("observation", mapped.PersonId),
            new("document", mapped.ExternalId),
            tupleKey with { CarryForward = true }
        ];
        ObservationWithdrawalKey[] roleKeys = [new("observation", mapped.PersonId), new("document", mapped.ExternalId), tupleKey];
        ObservationEvidence Evidence(string id, string locator, ObservationWithdrawalKey[] keys,
            string? group = null, string? groupMember = null, IReadOnlyList<string>? references = null) =>
            new(id, locator, "declaration", ObservedOn: null, references ?? [], SourceRecordId: mapped.Id, WithdrawalKeys: keys,
                WithdrawalGroup: group, WithdrawalGroupMember: groupMember);

        observations.Add(new PersonObservation(Evidence(mapped.PersonId, $"{mapped.Locator}/general/declarant", declarationKeys),
            mapped.PersonId, mapped.GivenName, mapped.FamilyName));
        observations.Add(new DeclarationObservation(Evidence(mapped.Id, mapped.Locator, declarationKeys),
            mapped.PersonId, mapped.ExternalId, mapped.Version, declaration.Type.Value, mapped.FiledAt,
            declaration.FiledAt?.Precision));

        var participationOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var holding in declaration.FinancialParticipations)
        {
            if (HatvpDeclarationMapping.ProfessionalLabel(holding.Issuer) is not { } issuer)
                continue;

            var issuerName = issuer.Normalize(NormalizationForm.FormC).ToUpperInvariant();
            var issuerKey = Digest(mapped.ExternalId, issuerName);
            var fingerprint = Digest(issuerKey, Quantity(holding.CapitalPercentage),
                Quantity(holding.ShareCount), Quantity(holding.ValuationEuro));
            var occurrence = participationOccurrences.GetValueOrDefault(fingerprint) + 1;
            participationOccurrences[fingerprint] = occurrence;
            var id = $"hatvp:interest:{Digest(mapped.Version, fingerprint)}:{occurrence.ToString(CultureInfo.InvariantCulture)}";
            // The filing does not identify individual holdings. Withdrawal follows the
            // disclosed issuer within the same filing even if its quantities change.
            ObservationWithdrawalKey[] keys = [..roleKeys, new("observation", $"hatvp:interest-issuer:{issuerKey}", CarryForward: true)];
            observations.Add(new InterestObservation(Evidence(id, holding.Locator, keys), mapped.PersonId,
                mapped.Id, "direct_financial_participation", issuer, holding.CapitalPercentage, holding.ShareCount,
                holding.ValuationEuro));
        }

        var organizations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in mapped.Positions)
        {
            var (start, end) = (position.StartsAt, position.EndsAt);
            ObservationWithdrawalKey[] keys = [..roleKeys,
                ..position.WithdrawalAliases.Select(id => new ObservationWithdrawalKey("observation", id))];
            observations.Add(new PositionObservation(Evidence(position.Id, position.MunicipalRoleLocator ?? position.Locator,
                    keys, position.MandateGroupId, position.MandateGroupMember, position.References),
                mapped.PersonId, position.OrganizationId, position.Title, position.Kind, "unknown",
                LowerDate(start), LowerDate(end), start?.Precision, end?.Precision,
                ParsedDateText(start), ParsedDateText(end), position.DateConflict, position.DeclaredRetained,
                MunicipalityCode: position.MunicipalityCode, MunicipalityCodeLocator: position.MunicipalityCodeLocator));

            if (position.OrganizationId is { } organizationId && position.OrganizationName is { } name &&
                organizations.Add(organizationId))
            {
                var kind = position.MunicipalityCode is null ? "declared_organization" : "declared_municipality";
                var sector = position.Kind == "public_mandate" && declaration.MandateOrganizationFieldLabel?.Value == "Nom de la société"
                    ? "unknown" : position.Sector ?? "unknown";
                observations.Add(new OrganizationObservation(Evidence(organizationId, position.Locator, roleKeys),
                    organizationId, name, kind, sector, null, [], []));
            }
        }
    }

    private static DateOnly? LowerDate(HatvpDate? date) =>
        date?.Earliest is { } earliest ? DateOnly.FromDateTime(earliest) : null;

    // Unparsed field contents may be arbitrary and the graph importer never published them.
    private static string? ParsedDateText(HatvpDate? date) => date?.Value is null ? null : date.SourceText;

    private static string? Quantity(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);

    private static string Digest(params string?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
}
