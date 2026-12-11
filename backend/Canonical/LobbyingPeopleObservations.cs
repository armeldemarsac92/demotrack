using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class LobbyingPeopleObservations(LobbyingConnector connector) : ISourceConnector
{
    public string SourceKey => LobbyingConnector.Source;

    internal static bool IsNamedPersonKey(string key) =>
        key.Split(':') is ["lobbying", "org", { Length: > 0 }, { Length: > 0 },
            "dirigeants" or "collaborateurs", { Length: 64 } digest]
        && digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken, includeNamedRoles: true);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var observations = new List<Observation>();
        var organizations = new HashSet<string>(StringComparer.Ordinal);
        var roleOccurrences = new HashSet<string>(StringComparer.Ordinal);
        var received = snapshot.Organizations.Count;
        var rejected = 0;

        foreach (var organization in snapshot.Organizations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var organizationId = OrganizationId(organization.IdentifierType, organization.Identifier);
            if (organizations.Add(organizationId))
            {
                var evidence = Evidence(organizationId, organization.Locator, organizationId);
                if (organization.WebsiteOrigin is { } website)
                    evidence = evidence with { References = [website] };
                observations.Add(new OrganizationObservation(
                    evidence, organizationId, organization.Name,
                    "registered_interest_organization", "unknown", organization.Category, [], RegistryIdentifiers(organization),
                    UsageName: organization.UsageName));
            }

            foreach (var exercise in organization.Exercises)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var exerciseId = $"{organizationId}:exercise:{exercise.Identifier.ToString(CultureInfo.InvariantCulture)}";
                var publishedAt = PublicationTime(exercise.PublishedAt);
                var exerciseEvidence = Evidence(exerciseId, exercise.Locator, exerciseId) with
                {
                    ObservedOn = ToDate(publishedAt),
                    WithdrawalKeys = [new ObservationWithdrawalKey("observation", organizationId)]
                };
                observations.Add(new LobbyingExerciseObservation(
                    exerciseEvidence, organizationId, exercise.Identifier, exercise.StartsAt, exercise.EndsAt,
                    publishedAt, exercise.PublishedAt, exercise.ExpenseBandEuro));
                received++;

                foreach (var entry in exercise.Activities)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var activityId = $"{organizationId}:activity:{Uri.EscapeDataString(entry.Identifier)}";
                    var activityPublishedAt = PublicationTime(entry.PublishedAt);
                    var activityEvidence = Evidence(activityId, entry.Locator, activityId) with
                    {
                        ObservedOn = ToDate(activityPublishedAt),
                        WithdrawalKeys =
                        [
                            new ObservationWithdrawalKey("observation", organizationId),
                            new ObservationWithdrawalKey("observation", exerciseId)
                        ]
                    };
                    observations.Add(new LobbyingActivityObservation(activityEvidence, organizationId, exercise.Identifier,
                        entry.Identifier, entry.Subject, entry.Domains, activityPublishedAt, entry.PublishedAt,
                        entry.Actions.Select(action => new LobbyingActionDetails(
                            action.Types, action.PublicOfficialCategories, action.DecisionTypes, action.Locator)).ToArray()));
                    received++;
                }
            }

            foreach (var client in organization.Clients)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var clientKey = OrganizationId(client.IdentifierType, client.Identifier);
                var mentionId = $"{organizationId}:client:{Uri.EscapeDataString(client.IdentifierType)}:{Uri.EscapeDataString(client.Identifier)}";
                var clientEvidence = Evidence(mentionId, client.Locator, mentionId) with
                {
                    WithdrawalKeys =
                    [
                        new ObservationWithdrawalKey("observation", organizationId),
                        new ObservationWithdrawalKey("observation", clientKey)
                    ]
                };
                observations.Add(new LobbyingClientObservation(clientEvidence, organizationId, client.IdentifierType,
                    client.Identifier, client.Name, client.IsFormer));
                received++;
            }

            foreach (var role in organization.NamedRoles ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                received++;
                if (string.IsNullOrWhiteSpace(role.GivenName) || string.IsNullOrWhiteSpace(role.FamilyName))
                {
                    rejected++;
                    continue;
                }

                var (category, positionKind, defaultTitle) = role.Kind switch
                {
                    LobbyingRoleKind.Management => ("dirigeants", "registered_management", "Dirigeant déclaré"),
                    LobbyingRoleKind.Representation => ("collaborateurs", "lobbying_representative",
                        "Personne déclarée comme chargée de la représentation d’intérêts"),
                    _ => throw new InvalidDataException("Une catégorie nominative du répertoire HATVP est inconnue.")
                };

                // This key identifies a declared row within a registration and category.
                string?[] fields = [role.GivenName, role.FamilyName, role.Function, role.Honorific];
                var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
                var occurrenceId = $"{organizationId}:{category}:{digest}";
                if (!roleOccurrences.Add(occurrenceId))
                {
                    continue;
                }

                var title = role.Function is { } function
                    ? HatvpDeclarationMapping.ProfessionalLabel(new HatvpField(function, role.Locator)) ?? defaultTitle
                    : defaultTitle;
                string[] name = [ObservationNames.Normalize(role.GivenName), ObservationNames.Normalize(role.FamilyName)];
                var nameDigest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(name)));
                // The withdrawal follows the reported name within this registration, including equivalent rows.
                var evidence = Evidence(occurrenceId, role.Locator, occurrenceId) with
                {
                    WithdrawalKeys =
                    [
                        new ObservationWithdrawalKey("observation", organizationId),
                        new ObservationWithdrawalKey("observation", $"{organizationId}:name:{nameDigest}", CarryForward: true)
                    ]
                };
                observations.Add(new PersonObservation(evidence with { ExternalId = $"{occurrenceId}:person" },
                    occurrenceId, role.GivenName.Trim(), role.FamilyName.Trim()));
                observations.Add(new PositionObservation(evidence, occurrenceId, organizationId, title,
                    positionKind, "unknown"));
            }
        }

        var document = snapshot.Document;
        return new ObservationSnapshot(SourceKey,
            new ObservationDocument(document.ExternalId, $"{document.Filename}:lobbying-facts-v4", document.Producer, document.Title,
                document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
                PublishedOn: null, document.Sha256, snapshot.ExportLastModified?.ToUniversalTime()),
            observations, received, rejected, new Dictionary<string, int>
            {
                ["organization"] = 3_300,
                ["position"] = 1,
                ["lobbying_exercise"] = 19_500,
                ["lobbying_activity"] = 90_000,
                ["lobbying_client"] = 18_000
            });
    }

    private static ObservationEvidence Evidence(string id, string locator, string recordId) =>
        new(id, locator, "declaration", ObservedOn: null, [], SourceRecordId: recordId);

    private static DateTime? PublicationTime(string? value) =>
        DateTime.TryParseExact(value, "dd/MM/yyyy 'à' HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var parsed) ? parsed : null;

    private static DateOnly? ToDate(DateTime? value) => value is { } time ? DateOnly.FromDateTime(time) : null;

    private static string OrganizationId(string type, string identifier) =>
        $"lobbying:org:{Uri.EscapeDataString(type)}:{Uri.EscapeDataString(identifier)}";

    private static string[] RegistryIdentifiers(LobbyingOrganization organization) => organization.IdentifierType switch
    {
        "SIREN" when EntrepriseConnector.IsSiren(organization.Identifier) => [$"siren:{organization.Identifier}"],
        "RNA" => [$"rna:{organization.Identifier}"],
        "HATVP" => [$"hatvp:{organization.Identifier}"],
        _ => []
    };
}
