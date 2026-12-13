using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record HatvpDeclarationRoleReading(
    string Title, string? Organization, HatvpDate? StartsAt = null, HatvpDate? EndsAt = null,
    bool? DeclaredRetained = null, IReadOnlyList<string>? References = null);

internal sealed record DeclaredPosition(
    string Id, string Kind, string Title, string? OrganizationId, string? OrganizationName, string? Sector,
    HatvpDate? StartsAt, HatvpDate? EndsAt, bool DateConflict, string Locator,
    IReadOnlyList<string> WithdrawalAliases, string? MandateGroupId, bool? DeclaredRetained,
    string? MunicipalityCode = null, string? MunicipalityCodeLocator = null, string? MunicipalRoleLocator = null,
    string? MandateGroupMember = null, IReadOnlyList<string>? References = null);

internal sealed record MappedDeclaration(
    string Id, string PersonId, string ExternalId, string Version, string Name, string GivenName, string FamilyName,
    string MandateNameKey, string? FiledAt, string Locator, string? PublicTitle, string? PublicTitleLocator,
    IReadOnlyList<DeclaredPosition> Positions);

internal static partial class HatvpDeclarationMapping
{
    private const int LabelLimit = 180;

    internal static MappedDeclaration Map(HatvpDeclaration declaration,
        IReadOnlyDictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>? readings = null)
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

        var activities = declaration.Activities.Select(activity =>
        {
            // The retained-activity checkbox applies to parliamentary DIA filings.
            bool? declaredRetained = (declaration.Type.Value, activity.Retained?.Value) switch
            {
                ("DIA", "true") => true,
                ("DIA", "false") => false,
                _ => null
            };
            var original = MapActivity(declarationKey, activity, declaredRetained,
                activity.Kind == "elected_mandate" ? $"hatvp:mandate:{Key(uuid, version)}" : null);
            return (Activity: activity, Original: original, DeclaredRetained: declaredRetained);
        }).ToArray();
        var sharedOriginalIds = readings is not null && activities.Any(item => readings.ContainsKey(item.Activity.Locator))
            ? activities.Select(item => item.Original?.Id).OfType<string>().GroupBy(id => id, StringComparer.Ordinal)
                .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal)
            : [];

        foreach (var (activity, original, declaredRetained) in activities)
        {
            if (readings?.TryGetValue(activity.Locator, out var approved) == true)
            {
                var roles = approved.GroupBy(reading => (reading.Title, reading.Organization,
                    Start: reading.StartsAt?.Value, End: reading.EndsAt?.Value)).Select(MergeRoleEvidence).ToArray();
                positions.AddRange(roles.Select(reading => ApprovedPosition(declarationKey, activity, original,
                        reading, roles.Length == 1, declaredRetained, original is not null && sharedOriginalIds.Contains(original.Id)))
                    .OrderBy(position => position.Id, StringComparer.Ordinal));
            }
            else if (original is not null)
            {
                positions.Add(original);
            }
        }

        return new MappedDeclaration($"hatvp:declaration:{declarationKey}", $"hatvp:person:{declarationKey}", uuid, version,
            name, declaration.GivenName.Value, declaration.FamilyName.Value,
            Key(declaration.GivenName.Value, declaration.FamilyName.Value), declaration.FiledAt?.Value,
            declaration.Locator, publicTitle, publicTitle is null ? null : titleField?.Locator,
            positions.DistinctBy(position => position.Id).ToArray());
    }

    private static DeclaredPosition? MapActivity(string declarationKey, HatvpActivity activity, bool? declaredRetained,
        string? mandateGroupId)
    {
        if (mandateGroupId is not null)
        {
            var mandate = ProfessionalLabel(activity.Title, limit: int.MaxValue);
            return mandate is null || EmptyMandateLabel().IsMatch(mandate) ? null
                : Position(declarationKey, activity.Kind, mandate, null, null, activity.StartsAt,
                    activity.EndsAt, activity.Locator, declaredRetained: declaredRetained) with
                {
                    Title = MandateTitle(mandate),
                    MandateGroupId = mandateGroupId
                };
        }

        var organization = ProfessionalLabel(activity.Organization);
        if (organization is null)
            return null;

        var title = ProfessionalLabel(activity.Title) ?? activity.Kind switch
        {
            "consulting" => "Activité de conseil déclarée",
            "management" => "Fonction dirigeante déclarée",
            _ => "Activité professionnelle déclarée"
        };
        return Position(declarationKey, activity.Kind, title, organization, null, activity.StartsAt,
            activity.EndsAt, activity.Locator, declaredRetained: declaredRetained);
    }

    private static HatvpDeclarationRoleReading MergeRoleEvidence(IEnumerable<HatvpDeclarationRoleReading> readings)
    {
        // A role can have several citations or raw spellings of the same typed date.
        var role = readings.MinBy(reading => JsonSerializer.Serialize(reading with { References = null }),
            StringComparer.Ordinal)!;
        return role with
        {
            References = readings.SelectMany(reading => reading.References ?? []).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray()
        };
    }

    private static DeclaredPosition ApprovedPosition(string declarationKey, HatvpActivity activity, DeclaredPosition? original,
        HatvpDeclarationRoleReading reading, bool single, bool? declaredRetained, bool sharedOriginalId)
    {
        // The XML row's dates and checkbox describe the row as a whole.
        var position = Position(declarationKey, activity.Kind, reading.Title, reading.Organization, null,
            reading.StartsAt ?? (single ? activity.StartsAt : null), reading.EndsAt ?? (single ? activity.EndsAt : null),
            activity.Locator, declaredRetained: reading.DeclaredRetained ?? (single ? declaredRetained : null));
        var sameRole = !sharedOriginalId && original is not null && position.Title == original.Title &&
            position.OrganizationId == original.OrganizationId &&
            position.StartsAt?.Value == original.StartsAt?.Value && position.EndsAt?.Value == original.EndsAt?.Value;
        var rowIdentity = original is null ? activity.Locator
            : sharedOriginalId ? Key(original.Id, activity.Locator) : original.Id;

        return position with
        {
            // A new reading may describe the same role as a separate structured row. Keep their withdrawals independent.
            Id = sameRole ? original!.Id : $"hatvp:position:{Key(position.Id, rowIdentity)}",
            WithdrawalAliases = original is null ? [] : [original.Id, ..original.WithdrawalAliases],
            MandateGroupId = original?.MandateGroupId,
            MandateGroupMember = original?.MandateGroupId is null || sameRole ? null : original.Id,
            References = reading.References
        };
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
            new[] { legacyId, previousId }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
            null, declaredRetained, municipalityCode?.Value, municipalityCode?.Locator, municipalRoleLocator);
    }

    private static string PositionId(string declarationKey, string kind, string title, string? organizationKey,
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

    private static string Key(params string?[] values) =>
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
