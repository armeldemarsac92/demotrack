using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed record DeclaredPosition(
    string Id, string Kind, string Title, string? OrganizationId, string? OrganizationName, string? Sector,
    HatvpDate? StartsAt, HatvpDate? EndsAt, bool DateConflict, string Locator,
    string? LegacyId, string? PreviousId, string? MandateGroupId, bool? DeclaredRetained,
    string? MunicipalityCode = null, string? MunicipalityCodeLocator = null, string? MunicipalRoleLocator = null,
    bool TitleIsPlaceholder = false);

internal sealed class HatvpImport(
    HatvpConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<HatvpImport> logger)
{
    private const string Source = HatvpConnector.Source;
    internal const string MappingVersion = "9";

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var snapshot = await connector.ReadAsync(token);
            // Stage a corrected mapping independently of any publication of the same XML bytes.
            snapshot = snapshot with { Document = snapshot.Document with { Id = $"{snapshot.Document.Id}:v{MappingVersion}" } };
            MappedDeclaration[] declarations;
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                if (snapshot.Declarations.Count < Math.Max(1_000, lease.Records * 0.8) ||
                    snapshot.Rejected > snapshot.Received / 20 ||
                    ExportIsOlder(snapshot.ExportLastModified, lease.LatestObservedExportLastModified))
                {
                    throw new InvalidDataException("La couverture ou la fraîcheur de l’export HATVP est anormale.");
                }

                declarations = snapshot.Declarations.Select(MappedDeclaration.Map).ToArray();
            }

            var unchanged = snapshot.Document.Id == lease.AcceptedDocumentId;
            // A legacy publication already has the observations needed for its initial journal entry.
            if (snapshot.Document.Id != (lease.AcceptedDocumentId ?? lease.CurrentDocumentId))
            {
                await graph.WriteHatvpAsync(runId, snapshot.Document, declarations, token);
            }

            var positions = declarations.Sum(declaration => declaration.Positions.Count);
            var conflicts = declarations.Sum(declaration => declaration.Positions.Count(position => position.DateConflict));
            await graph.AcceptHatvpSnapshotAsync(runId, snapshot, unchanged, positions, conflicts,
                clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(Source, "received", snapshot.Received);
            ImportRunner.Count(Source, "rejected", snapshot.Rejected);
            ImportRunner.Count(Source, "excluded", snapshot.Excluded);
            ImportRunner.Count(Source, "identity_unresolved", declarations.Length);
            ImportRunner.Count(Source, "contradiction", conflicts);
            logger.LogInformation(
                "Import {Source} {ImportId}. {Received} déclarations reçues, {Declarations} retenues, {Positions} fonctions déclarées, {Conflicts} périodes contradictoires, photographie inchangée {Unchanged}",
                Source, runId, snapshot.Received, declarations.Length, positions, conflicts, unchanged);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");

    private static bool ExportIsOlder(DateTimeOffset? current, string? previous) =>
        current is { } currentValue && DateTimeOffset.TryParse(previous, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var previousValue) && currentValue < previousValue;
}

internal sealed partial record MappedDeclaration(
    string Id, string PersonId, string ExternalId, string Version, string Name, string GivenName, string FamilyName,
    string MandateNameKey, string? FiledAt, string Locator, string? PublicTitle, string? PublicTitleLocator,
    IReadOnlyList<DeclaredPosition> Positions)
{
    private const int LabelLimit = 180;

    internal static MappedDeclaration Map(HatvpDeclaration declaration) => Map(declaration, keepDuplicates: false);

    internal static MappedDeclaration Map(HatvpDeclaration declaration, bool keepDuplicates)
    {
        var uuid = Guid.Parse(declaration.Uuid.Value).ToString("D");
        var version = declaration.Version.Value;
        var name = $"{declaration.GivenName.Value} {declaration.FamilyName.Value}";
        var declarationKey = Key(uuid, version, name);
        var positions = new List<DeclaredPosition>();
        var titleField = ProfessionalLabel(declaration.PublishedPublicTitle) is not null
            ? declaration.PublishedPublicTitle : declaration.PublicTitle;
        var publicTitle = ProfessionalLabel(titleField);
        var municipalityCode = MandateMunicipalityCode(declaration);
        var institutionField = MandateInstitution(declaration, municipalityCode);
        // The PDF heading can describe another office held by the same declarant.
        var mandateTitle = municipalityCode is null ? publicTitle : ProfessionalLabel(declaration.PublicTitle);
        if (mandateTitle is not null && institutionField is not null)
        {
            // Carry forward withdrawals of the same mandate under its previous derived ID.
            var legacyOrganization = ProfessionalLabel(declaration.MandateOrganizationFieldLabel);
            positions.Add(Position(declarationKey, "public_mandate", mandateTitle, institutionField.Value, "public",
                declaration.MandateStart, declaration.MandateEnd, institutionField.Locator, legacyOrganization,
                municipalityCode: municipalityCode, legacyTitle: publicTitle,
                municipalRoleLocator: municipalityCode is null ? null : declaration.PublicTitle?.Locator));
        }

        foreach (var activity in declaration.Activities)
        {
            // The retained-activity checkbox applies to parliamentary DIA filings.
            bool? declaredRetained = (declaration.Type.Value, activity.Retained?.Value) switch
            {
                ("DIA", "true") => true,
                ("DIA", "false") => false,
                _ => null
            };
            if (activity.Kind == "elected_mandate")
            {
                var mandate = ProfessionalLabel(activity.Title, limit: int.MaxValue);
                if (mandate is not null && !EmptyMandateLabel().IsMatch(mandate))
                {
                    var position = Position(declarationKey, activity.Kind, mandate, null, null, activity.StartsAt,
                        activity.EndsAt, activity.Locator, declaredRetained: declaredRetained);
                    positions.Add(position with
                    {
                        Title = MandateTitle(mandate),
                        MandateGroupId = $"hatvp:mandate:{Key(uuid, version)}"
                    });
                }

                continue;
            }

            var organization = ProfessionalLabel(activity.Organization);
            if (organization is null)
            {
                continue;
            }

            var specificTitle = ProfessionalLabel(activity.Title);
            var title = specificTitle ?? activity.Kind switch
            {
                "consulting" => "Activité de conseil déclarée",
                "management" => "Fonction dirigeante déclarée",
                _ => "Activité professionnelle déclarée"
            };
            positions.Add(Position(declarationKey, activity.Kind, title, organization, null, activity.StartsAt,
                activity.EndsAt, activity.Locator, declaredRetained: declaredRetained) with
            {
                TitleIsPlaceholder = specificTitle is null
            });
        }

        return new MappedDeclaration($"hatvp:declaration:{declarationKey}", $"hatvp:person:{declarationKey}", uuid, version,
            name, declaration.GivenName.Value, declaration.FamilyName.Value,
            Key(declaration.GivenName.Value, declaration.FamilyName.Value), declaration.FiledAt?.Value,
            declaration.Locator, publicTitle, publicTitle is null ? null : titleField?.Locator,
            keepDuplicates ? positions : positions.DistinctBy(position => position.Id).ToArray());
    }

    private static HatvpField? MandateMunicipalityCode(HatvpDeclaration declaration) =>
        declaration.MandateOrganizationFieldLabel?.Value == "Commune"
        && declaration.MandateType?.Value == "Maire ou adjoint municipal"
        && declaration.MandateOrganizationCode is { } code
        && code.Value != "00000" && MunicipalityCodeFormat().IsMatch(code.Value)
            ? code : null;

    private static HatvpField? MandateInstitution(HatvpDeclaration declaration, HatvpField? municipalityCode)
    {
        // The metadata caption identifies what the provider asked, and organe/labelOrgane supplies the answer.
        var value = declaration.MandateOrganizationValue;
        var caption = declaration.MandateOrganizationFieldLabel?.Value;
        return (municipalityCode is not null || caption is "AAI" or "EPCI" or "Intitulé du ministère" or "Nom de la société")
            && ProfessionalLabel(value) is not null
            && !string.Equals(value!.Value, caption, StringComparison.OrdinalIgnoreCase)
            ? value : null;
    }

    private static DeclaredPosition Position(
        string declarationKey, string kind, string title, string? organization, string? sector,
        HatvpDate? start, HatvpDate? end, string locator, string? legacyOrganization = null, bool? declaredRetained = null,
        HatvpField? municipalityCode = null, string? legacyTitle = null, string? municipalRoleLocator = null)
    {
        var organizationKey = municipalityCode is not null ? Key(declarationKey, "commune", municipalityCode.Value)
            : organization is not null ? Key(declarationKey, organization) : null;
        var id = PositionId(declarationKey, kind, title, organizationKey, start?.Value, end?.Value);
        // Earlier imports left year-only dates out of the position ID.
        var previousStart = start?.Precision == "year" ? null : start?.Value;
        var previousEnd = end?.Precision == "year" ? null : end?.Value;
        var previousId = organizationKey is not null && (previousStart != start?.Value || previousEnd != end?.Value)
            ? PositionId(declarationKey, kind, title, organizationKey, previousStart, previousEnd)
            : null;
        var legacyId = legacyOrganization is not null && legacyOrganization != organization
            ? PositionId(declarationKey, kind, legacyTitle ?? title, Key(declarationKey, legacyOrganization), previousStart, previousEnd)
            : null;
        var dateConflict = start?.Earliest > end?.Latest;
        return new DeclaredPosition(id, kind, title, organizationKey is null ? null : $"hatvp:org:{organizationKey}",
            organization, sector, start, end, dateConflict, locator,
            legacyId, previousId, null, declaredRetained, municipalityCode?.Value, municipalityCode?.Locator, municipalRoleLocator);
    }

    internal static string PositionId(string declarationKey, string kind, string title, string? organizationKey,
        string? start, string? end) =>
        $"hatvp:position:{Key(declarationKey, kind, title, organizationKey, start, end)}";

    private static string MandateTitle(string label)
    {
        if (label.Length <= LabelLimit)
        {
            return label;
        }

        var lead = label.AsSpan(0, LabelLimit - 1);
        var separator = lead.IndexOfAny(',', ';', '\n');
        var end = separator > 1 ? separator : lead.LastIndexOf(' ');
        return end > 1 ? lead[..end].TrimEnd().ToString() + "…" : "Mandat déclaré";
    }

    internal static string? ProfessionalLabel(HatvpField? field, int limit = LabelLimit)
    {
        var label = field?.Value.Trim();
        return label is { Length: > 1 } && label.Length <= limit && label.Any(char.IsLetter) &&
            !label.Contains('@') && !label.Contains('<') && !label.Contains('>') && !Phone().IsMatch(label) &&
            !MissingLabel().IsMatch(label) ? label : null;
    }

    internal static string Key(params string?[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    [GeneratedRegex(@"\A(?:[0-9]{5}|2[AB][0-9]{3})\z", RegexOptions.CultureInvariant)]
    private static partial Regex MunicipalityCodeFormat();

    [GeneratedRegex(@"\b(?:\+33\s*|0)\d(?:[\s.\-]*\d{2}){4}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();

    [GeneratedRegex(@"\A(?:néant|non renseigné[es]?|non applicable|sans objet|n/?a)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingLabel();

    [GeneratedRegex(@"\A(?:r\.?\s*a\.?\s*s|rien à signaler|aucun(?:e)?|non)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyMandateLabel();
}
