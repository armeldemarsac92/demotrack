using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class HatvpObservations(HatvpConnector connector) : ISourceConnector
{
    private const string MappingVersion = "4";

    public string SourceKey => HatvpConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        if (snapshot.Rejected > snapshot.Received / 20)
        {
            throw new InvalidDataException("L’export HATVP contient trop de déclarations d’intérêts invalides.");
        }

        var observations = new List<Observation>(snapshot.Declarations.Count * 2);
        foreach (var declaration in snapshot.Declarations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendDeclaration(declaration, observations);
        }

        var document = snapshot.Document;
        return new ObservationSnapshot(SourceKey,
            new ObservationDocument(document.ExternalId, $"{document.Filename}:v{MappingVersion}", document.Producer, document.Title,
                document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
                PublishedOn: null, document.Sha256, snapshot.ExportLastModified?.ToUniversalTime()),
            observations, snapshot.Received, snapshot.Rejected, new Dictionary<string, int> { ["declaration"] = 1_000 });
    }

    private static void AppendDeclaration(HatvpDeclaration declaration, List<Observation> observations)
    {
        var mapped = HatvpDeclarationMapping.Map(declaration);
        var tupleKey = new ObservationWithdrawalKey("document", $"hatvp:parliament-tuple:{mapped.ExternalId}:{mapped.Version}");
        ObservationWithdrawalKey[] declarationKeys =
        [
            new("observation", mapped.PersonId),
            new("document", mapped.ExternalId),
            tupleKey with { CarryForward = true }
        ];
        ObservationWithdrawalKey[] roleKeys = [new("observation", mapped.PersonId), new("document", mapped.ExternalId), tupleKey];
        ObservationEvidence Evidence(string id, string locator, ObservationWithdrawalKey[] keys, string? group = null) =>
            new(id, locator, "declaration", ObservedOn: null, [], SourceRecordId: mapped.Id, WithdrawalKeys: keys,
                WithdrawalGroup: group);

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

        var activities = declaration.Activities.ToDictionary(item => item.Locator, StringComparer.Ordinal);
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in mapped.Positions)
        {
            var source = activities.GetValueOrDefault(position.Locator);
            var (start, end) = position.Kind == "public_mandate"
                ? (declaration.MandateStart, declaration.MandateEnd)
                : (source?.StartsAt, source?.EndsAt);
            var keys = roleKeys.Concat(new[] { position.LegacyId, position.PreviousId }
                .OfType<string>().Distinct(StringComparer.Ordinal).Select(id => new ObservationWithdrawalKey("observation", id)))
                .ToArray();
            observations.Add(new PositionObservation(Evidence(position.Id, position.MunicipalRoleLocator ?? position.Locator,
                    keys, position.MandateGroupId),
                mapped.PersonId, position.OrganizationId, position.Title, position.Kind, "unknown",
                LowerDate(start), LowerDate(end), position.StartPrecision, position.EndPrecision,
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
