using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class LobbyingPeopleObservations(LobbyingConnector connector)
{
    internal const string MappingVersion = "agora_repertoire_opendata.json:lobbying-facts-v5";
    private const string MappingRevisionMarker = ":lobbying-facts-v";

    internal static int MappingRevision(string version)
    {
        var marker = version.LastIndexOf(MappingRevisionMarker, StringComparison.Ordinal);
        return marker >= 0 && int.TryParse(version.AsSpan(marker + MappingRevisionMarker.Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ? revision : 0;
    }

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken, includeNamedRoles: true);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var observations = new List<Observation>();
        var roleOccurrences = new HashSet<string>(StringComparer.Ordinal);
        var received = snapshot.Organizations.Count;
        var rejected = 0;

        foreach (var declarations in snapshot.Organizations.GroupBy(
            organization => OrganizationId(organization.IdentifierType, organization.Identifier), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = declarations.First();
            var categories = declarations.Select(row => row.Category).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var sectors = declarations.SelectMany(row => row.Sectors).Distinct(StringComparer.Ordinal).ToArray();
            var locators = declarations.Select(row => row.Locator).Distinct(StringComparer.Ordinal).ToArray();
            var evidence = Evidence(declarations.Key, first.Locator, declarations.Key);
            if (first.WebsiteOrigin is { } website)
                evidence = evidence with { References = [website] };
            observations.Add(new OrganizationObservation(
                evidence, declarations.Key, first.Name, "registered_interest_organization", "unknown",
                categories.Length > 1 ? "Représentant d’intérêts" : first.Category, [], RegistryIdentifiers(first),
                UsageName: first.UsageName, LobbyingSectors: sectors, LobbyingCategories: categories, LobbyingLocators: locators));
        }

        foreach (var organization in snapshot.Organizations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var organizationId = OrganizationId(organization.IdentifierType, organization.Identifier);
            foreach (var exercise in organization.Exercises)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var exerciseId = $"{organizationId}:exercise:{exercise.Identifier.ToString(CultureInfo.InvariantCulture)}";
                var publishedAt = PublicationTime(exercise.PublishedAt);
                var exerciseEvidence = Evidence(exerciseId, exercise.Locator, exerciseId) with
                {
                    ObservedOn = ToDate(publishedAt),
                    WithdrawalAliases = [organizationId]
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
                        WithdrawalAliases = [organizationId, exerciseId]
                    };
                    observations.Add(new LobbyingActivityObservation(activityEvidence, organizationId, exercise.Identifier,
                        entry.Identifier, entry.Subject, entry.Domains, activityPublishedAt, entry.PublishedAt,
                        entry.Actions.Select(action => new LobbyingActionDetails(
                            action.Types, action.PublicOfficialCategories, action.DecisionTypes, action.Beneficiaries, action.Locator)).ToArray()));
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
                    WithdrawalAliases = organizationId == clientKey ? [organizationId] : [organizationId, clientKey]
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
                var digest = MappedDeclaration.Key(role.GivenName, role.FamilyName, role.Function, role.Honorific);
                var occurrenceId = $"{organizationId}:{category}:{digest}";
                if (!roleOccurrences.Add(occurrenceId))
                {
                    continue;
                }

                var title = role.Function is { } function
                    ? MappedDeclaration.ProfessionalLabel(new HatvpField(function, role.Locator)) ?? defaultTitle
                    : defaultTitle;
                var nameDigest = MappedDeclaration.Key(
                    ObservationNames.Normalize(role.GivenName), ObservationNames.Normalize(role.FamilyName));
                var nameKey = $"{organizationId}:name:{nameDigest}";
                // The withdrawal follows the reported name within this registration, including equivalent rows.
                var evidence = Evidence(occurrenceId, role.Locator, occurrenceId) with
                {
                    WithdrawalAliases = [organizationId, nameKey],
                    CarryWithdrawal = nameKey
                };
                observations.Add(new PersonObservation(evidence with { ExternalId = $"{occurrenceId}:person" },
                    occurrenceId, role.GivenName.Trim(), role.FamilyName.Trim()));
                observations.Add(new PositionObservation(evidence, occurrenceId, organizationId, title,
                    positionKind, "unknown"));
            }
        }

        var document = snapshot.Document;
        return new ObservationSnapshot(LobbyingConnector.Source,
            new ObservationDocument(document.ExternalId, MappingVersion, document.Producer, document.Title,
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
