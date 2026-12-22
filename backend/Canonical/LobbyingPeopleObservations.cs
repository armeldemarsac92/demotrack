using System.Globalization;
using System.Text.RegularExpressions;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class LobbyingPeopleObservations(LobbyingConnector connector) : ISnapshotReader
{
    internal const string MappingVersion = "agora_repertoire_opendata.json:lobbying-facts-v7";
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
            organization => LobbyingConnector.OrganizationId(organization.IdentifierType, organization.Identifier), StringComparer.Ordinal))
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
                UsageName: first.UsageName, LobbyingSectors: sectors, LobbyingCategories: categories, LobbyingLocators: locators)
            {
                IdentifierOrigin = LobbyingConnector.VerifiedSiren(first.IdentifierType, first.Identifier) is { } siren
                    ? DeclarationOrigin(siren, declarations.Key) : null,
                Presence = ReadPresence(declarations, declarations.Key)
            });
        }

        foreach (var organization in snapshot.Organizations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var organizationId = LobbyingConnector.OrganizationId(organization.IdentifierType, organization.Identifier);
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
                var clientKey = LobbyingConnector.OrganizationId(client.IdentifierType, client.Identifier);
                var mentionId = $"{organizationId}:client:{Uri.EscapeDataString(client.IdentifierType)}:{Uri.EscapeDataString(client.Identifier)}";
                var clientEvidence = Evidence(mentionId, client.Locator, mentionId) with
                {
                    WithdrawalAliases = organizationId == clientKey ? [organizationId] : [organizationId, clientKey]
                };
                observations.Add(new LobbyingClientObservation(clientEvidence, organizationId, client.IdentifierType,
                    client.Identifier, client.Name, client.IsFormer, client.AddedAt, client.DeactivatedAt, client.CeasedOn)
                {
                    IdentifierOrigin = ClientOrigin(organizationId, organization.Locator, client.IdentifierType,
                        client.Identifier, mentionId, client.Locator)
                });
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

    private static OrganizationPresence? ReadPresence(IEnumerable<LobbyingOrganization> declarations, string registration)
    {
        var first = declarations.First();
        var origin = first.IdentifierType switch
        {
            "SIREN" when LobbyingConnector.VerifiedSiren(first.IdentifierType, first.Identifier) is { } siren =>
                DeclarationOrigin(siren, registration),
            "RNA" when Regex.IsMatch(first.Identifier, @"\AW[0-9]{9}\z") =>
                DeclarationOrigin("rna", first.Identifier, registration),
            "HATVP" => DeclarationOrigin("hatvp", first.Identifier, registration),
            _ => null
        };
        if (origin is null)
            return null;

        var declaredSites = declarations.Where(row => row.HasWebsite).Select(row => row.Website).Distinct().ToArray();
        var websites = declaredSites.OfType<OrganizationSite>().ToArray();
        if (websites.Length == 0)
            return null;

        var category = first.Category is null ? null : ObservationNames.Normalize(first.Category);
        var name = ObservationNames.Normalize(first.Name);
        // The observation cites the first publication. Other declarations can reserve a host,
        // but cannot supply a missing assertion or override incompatible declarations.
        if (first.Website is null || declaredSites.Length != 1 || name.Length == 0 || !InstitutionalCategory(category) ||
            declarations.Any(row => row.Category is null || ObservationNames.Normalize(row.Category) != category ||
                ObservationNames.Normalize(row.Name) != name))
            return new OrganizationPresence(origin, OrganizationExtent.Unspecified,
                websites.Select(site => site with { IsHomepage = false }).Distinct().ToArray(), null);

        // Missing permission, a missing address or inconsistent fingerprints all preclude an address claim.
        var addresses = declarations.Select(row => row.Address).Distinct().ToArray();
        var address = addresses.Length == 1 ? addresses[0] : null;
        return new OrganizationPresence(origin, OrganizationExtent.Whole, websites, address);
    }

    private static bool InstitutionalCategory(string? category) => category is
        "association" or "syndicat" or "organisation syndicale et professionnelle" or "organisation professionnelle" or
        "federation professionnelle" or "chambre consulaire" or "fondation" or "societe commerciale" or
        "societe commerciale et civile autre que cabinet d avocats et societe de conseil" or
        "societe civile autre que cabinet d avocats" or "cooperative agricole" or
        "etablissement public exercant une activite industrielle et commerciale" or "organisme de recherche";

    private static ObservationEvidence Evidence(string id, string locator, string recordId) =>
        new(id, locator, "declaration", ObservedOn: null, [], SourceRecordId: recordId);

    private static DateTime? PublicationTime(string? value) =>
        DateTime.TryParseExact(value, "dd/MM/yyyy 'à' HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var parsed) ? parsed : null;

    private static DateOnly? ToDate(DateTime? value) => value is { } time ? DateOnly.FromDateTime(time) : null;

    // The declarant attests its identity in the public register. The editor of
    // the export only publishes that declaration.
    private static AttestationOrigin DeclarationOrigin(string siren, string registration) =>
        DeclarationOrigin("siren", siren, registration);

    private static AttestationOrigin DeclarationOrigin(string identifierType, string identifier, string registration) =>
        new($"declarant:{identifierType}:{identifier}", registration, IsOriginal: true);

    private static AttestationOrigin? ClientOrigin(string organization, string registrationLocator, string identifierType,
        string identifier, string externalId, string locator) =>
        identifierType == "SIREN" && BusinessNumbers.IsSiren(identifier) &&
        externalId == $"{organization}:client:SIREN:{identifier}" &&
        Regex.IsMatch(registrationLocator, @"\A\$\.publications\[[0-9]+\]\z") &&
        Regex.IsMatch(locator, @"\A\$\.publications\[[0-9]+\]\.clients\[[0-9]+\]\z") &&
        locator.StartsWith(registrationLocator + ".clients[", StringComparison.Ordinal)
            ? new("declarant:" + organization, externalId, IsOriginal: true) : null;

    internal static AttestationOrigin? RestoreClientOrigin(RecordedLobbyingClient record)
    {
        if (record.Source != LobbyingConnector.Source || record.BatchUrl != LobbyingConnector.ExportUrl ||
            record.DocumentUrl != LobbyingConnector.ExportUrl || record.RegistrantExternalId != record.OrganizationKey ||
            record.RegistrantRecordId != record.OrganizationKey || record.ClientRecordId != record.ExternalId ||
            !Regex.IsMatch(record.RegistrantLocator, @"\A\$\.publications\[[0-9]+\]\z"))
            return null;

        foreach (var locator in record.RegistrantLocators ?? [record.RegistrantLocator])
            if (ClientOrigin(record.OrganizationKey, locator, record.IdentifierType, record.Identifier,
                record.ExternalId, record.Locator) is { } origin)
                return origin;
        return null;
    }

    internal static string[] ClientWithdrawalAliases(RecordedLobbyingClient record) =>
        [record.OrganizationKey, LobbyingConnector.OrganizationId(record.IdentifierType, record.Identifier)];

    internal static RecoveredOrganizationIdentifier? RestoreIdentifierOrigin(RecordedOrganizationIdentifier record)
    {
        if (record is not { OrganizationKind: "registered_interest_organization", AssertionKind: "declaration", Siren: { } siren } ||
            !BusinessNumbers.IsSiren(siren) || record.Scope != "" || record.Url != LobbyingConnector.ExportUrl ||
            record.Entity != LobbyingConnector.OrganizationId("SIREN", siren) || record.ExternalId != record.Entity ||
            record.SourceRecordId != record.ExternalId || !record.Locator.StartsWith("$.publications[", StringComparison.Ordinal) ||
            !record.Locator.EndsWith(']'))
            return null;
        return new(DeclarationOrigin(siren, record.Entity));
    }

    private static string[] RegistryIdentifiers(LobbyingOrganization organization) => organization.IdentifierType switch
    {
        "SIREN" when EntrepriseConnector.IsSiren(organization.Identifier) => [$"siren:{organization.Identifier}"],
        "RNA" => [$"rna:{organization.Identifier}"],
        "HATVP" => [$"hatvp:{organization.Identifier}"],
        _ => []
    };
}
