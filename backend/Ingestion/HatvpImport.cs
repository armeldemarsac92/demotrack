using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed record DeclaredPosition(
    string Id, string Kind, string Title, string OrganizationId, string OrganizationName, string? Sector,
    string? StartDate, string? StartPrecision, string? EndDate, string? EndPrecision, bool DateConflict, string Locator);

internal sealed record MappedDeclaration(
    string Id, string PersonId, string ExternalId, string Version, string Name, string? FiledAt,
    string Locator, IReadOnlyList<DeclaredPosition> Positions);

internal sealed partial class HatvpImport(
    HatvpConnector connector, GraphStore graph, ImportRunner runner, TimeProvider clock, ILogger<HatvpImport> logger)
{
    private const string Source = HatvpConnector.Source;

    public Task<bool> RunAsync(CancellationToken cancellationToken) =>
        runner.RunAsync(Source, async (runId, lease, token) =>
        {
            var snapshot = await connector.ReadAsync(token);
            MappedDeclaration[] declarations;
            using (var validation = Telemetry.Activities.StartActivity("quality.validate"))
            {
                if (snapshot.Declarations.Count < Math.Max(1_000, lease.Records * 0.8) ||
                    snapshot.Rejected > snapshot.Received / 20 ||
                    ExportIsOlder(snapshot.ExportLastModified, lease.LatestObservedExportLastModified))
                {
                    throw new InvalidDataException("La couverture ou la fraîcheur de l’export HATVP est anormale.");
                }

                declarations = snapshot.Declarations.Select(Map).ToArray();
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

    private static MappedDeclaration Map(HatvpDeclaration declaration)
    {
        var uuid = Guid.Parse(declaration.Uuid.Value).ToString("D");
        var version = declaration.Version.Value;
        var name = $"{declaration.GivenName.Value} {declaration.FamilyName.Value}";
        var declarationKey = Key(uuid, version, name);
        var positions = new List<DeclaredPosition>();
        var publicTitle = ProfessionalLabel(declaration.PublishedPublicTitle) ?? ProfessionalLabel(declaration.PublicTitle);
        var institution = ProfessionalLabel(declaration.MandateBody) ?? ProfessionalLabel(declaration.PublicBody);
        if (publicTitle is not null && institution is not null)
        {
            positions.Add(Position(declarationKey, "public_mandate", publicTitle, institution, "public",
                declaration.MandateStart, declaration.MandateEnd, declaration.Locator + "/general"));
        }

        foreach (var activity in declaration.Activities)
        {
            var organization = ProfessionalLabel(activity.Organization);
            if (organization is null)
            {
                continue;
            }

            var title = ProfessionalLabel(activity.Title) ?? activity.Kind switch
            {
                "consulting" => "Activité de conseil déclarée",
                "management" => "Fonction dirigeante déclarée",
                _ => "Activité professionnelle déclarée"
            };
            positions.Add(Position(declarationKey, activity.Kind, title, organization, null, activity.StartsAt,
                activity.EndsAt, activity.Locator));
        }

        return new MappedDeclaration($"hatvp:declaration:{declarationKey}", $"hatvp:person:{declarationKey}", uuid, version,
            name, declaration.FiledAt?.Value, declaration.Locator, positions.DistinctBy(position => position.Id).ToArray());
    }

    private static DeclaredPosition Position(
        string declarationKey, string kind, string title, string organization, string? sector,
        HatvpDate? start, HatvpDate? end, string locator)
    {
        var organizationKey = Key(declarationKey, organization);
        var positionKey = Key(declarationKey, kind, title, organizationKey, start?.Value, end?.Value);
        var dateConflict = start?.Value is not null && end?.Value is not null && start.Precision == end.Precision &&
            string.CompareOrdinal(start.Value, end.Value) > 0;
        return new DeclaredPosition($"hatvp:position:{positionKey}", kind, title, $"hatvp:org:{organizationKey}", organization,
            sector, start?.Value, start?.Precision, end?.Value, end?.Precision, dateConflict, locator);
    }

    private static string? ProfessionalLabel(HatvpField? field)
    {
        var label = field?.Value.Trim();
        return label is { Length: > 1 and <= 180 } && label.Any(char.IsLetter) &&
            !label.Contains('@') && !label.Contains('<') && !label.Contains('>') && !Phone().IsMatch(label) &&
            !MissingLabel().IsMatch(label) ? label : null;
    }

    private static string Key(params string?[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    [GeneratedRegex(@"\b(?:\+33\s*|0)\d(?:[\s.\-]*\d{2}){4}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();

    [GeneratedRegex(@"\A(?:néant|non renseigné[es]?|non applicable|sans objet|n/?a)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingLabel();
}
