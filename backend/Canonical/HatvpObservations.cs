using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class HatvpObservations
{
    internal const string MappingVersion = "declarations.xml:v6";

    internal static ObservationSnapshot BuildSnapshot(HatvpSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Rejected > snapshot.Received / 20)
            throw new InvalidDataException("L’export HATVP contient trop de déclarations invalides.");

        var observations = new List<Observation>();
        foreach (var declaration in snapshot.Declarations)
        {
            token.ThrowIfCancellationRequested();
            Append(declaration, observations);
        }

        var document = snapshot.Document;
        return new ObservationSnapshot(HatvpConnector.Source,
            new ObservationDocument(document.ExternalId, MappingVersion, document.Producer, document.Title,
                document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
                null, document.Sha256, snapshot.ExportLastModified?.ToUniversalTime()),
            observations, snapshot.Received, snapshot.Rejected,
            // A richer edition cannot be replaced by a reader missing its holdings.
            new Dictionary<string, int> { ["declaration"] = 1_000, ["position"] = 0, ["organization"] = 0, ["interest"] = 0 });
    }

    private static void Append(HatvpDeclaration declaration, List<Observation> observations)
    {
        var filing = MappedDeclaration.Map(declaration);
        var edition = $"hatvp:parliament-tuple:{filing.ExternalId}:{filing.Version}";
        string[] documents = [filing.ExternalId, edition];
        ObservationEvidence Evidence(string id, string locator, bool author = false) =>
            new(id, locator, "declaration", null, [], SourceRecordId: filing.Id, WithdrawalAliases: [filing.PersonId],
                DocumentAliases: documents, CarryWithdrawal: author ? edition : null);

        observations.Add(new PersonObservation(Evidence(filing.PersonId, $"{filing.Locator}/general/declarant", true),
            filing.PersonId, filing.GivenName, filing.FamilyName));
        observations.Add(new DeclarationObservation(Evidence(filing.Id, filing.Locator, true), filing.PersonId,
            filing.ExternalId, filing.Version, declaration.Type.Value, filing.FiledAt, declaration.FiledAt?.Precision));

        // The entire structured filing belongs to one edition, including its existing roles and their prior keys.
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in filing.Positions)
        {
            var (start, end) = (position.StartsAt, position.EndsAt);
            var prior = new[] { position.LegacyId, position.PreviousId }.OfType<string>().Distinct().ToArray();
            var evidence = Evidence(position.Id, position.MunicipalRoleLocator ?? position.Locator) with
            {
                WithdrawalAliases = [filing.PersonId, .. prior],
                WithdrawalGroup = position.MandateGroupId,
                WithdrawalMember = position.MandateGroupId is null ? null : position.Id,
                MemberAliases = position.MandateGroupId is null ? null : []
            };
            observations.Add(new PositionObservation(evidence, filing.PersonId, position.OrganizationId,
                position.Title, position.Kind, "unknown", LowerDate(start), LowerDate(end),
                EffectiveFromPrecision: start?.Precision, EffectiveToPrecision: end?.Precision,
                TemporalConflict: position.DateConflict, EffectiveFromRaw: ParsedText(start), EffectiveToRaw: ParsedText(end),
                DeclaredRetained: position.DeclaredRetained, MunicipalityCode: position.MunicipalityCode,
                MunicipalityCodeLocator: position.MunicipalityCodeLocator));

            if (position.OrganizationId is { } id && position.OrganizationName is { } name && organizations.Add(id))
            {
                var kind = position.MunicipalityCode is null ? "declared_organization" : "declared_municipality";
                var sector = position.Kind == "public_mandate" && declaration.MandateOrganizationFieldLabel?.Value == "Nom de la société"
                    ? "unknown" : position.Sector ?? "unknown";
                observations.Add(new OrganizationObservation(Evidence(id, position.Locator), id, name, kind, sector, null, [], []));
            }
        }
    }

    private static DateOnly? LowerDate(HatvpDate? date) =>
        date?.Earliest is { } earliest ? DateOnly.FromDateTime(earliest) : null;

    private static string? ParsedText(HatvpDate? date) => date?.Value is null ? null : date.SourceText;
}
