using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class DilaObservations(DilaConnector connector) : ISourceConnector
{
    private const string MappingVersion = "rules:1";

    public string SourceKey => DilaConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken);
        if (snapshot.Organizations.Count == 0 || snapshot.Positions.Count == 0)
        {
            throw new InvalidDataException("Le référentiel DILA ne contient aucun service ou aucune affectation.");
        }

        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        var edition = DateOnly.ParseExact(document.PublishedAt!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var observations = new List<Observation>(
            snapshot.Organizations.Count + snapshot.Positions.Count * 2 + snapshot.Hierarchy.Count);

        var administrativeServiceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var organization in snapshot.Organizations)
        {
            if (!organization.IsDirectory)
                administrativeServiceIds.Add(organization.Id);

            observations.Add(new OrganizationObservation(
                new ObservationEvidence(organization.Id, organization.Locator, "official_record", edition,
                    organization.RecordUrl is { } url ? [url] : []),
                organization.Id, organization.Name, organization.IsDirectory ? "directory_group" : "administrative_service",
                "public", organization.Type, organization.FormerNames, RegistryIdentifiers(organization),
                organization.InvalidSiret));
        }

        foreach (var position in snapshot.Positions)
        {
            var evidence = new ObservationEvidence(
                position.Id, position.Locator, "official_record", edition, position.OfficialReferences);
            observations.Add(new PersonObservation(
                evidence with { ExternalId = position.PersonId, SourceRecordId = position.Id },
                position.PersonId, position.GivenName, position.FamilyName));
            observations.Add(new PositionObservation(
                evidence, position.PersonId, position.OrganizationId, position.Title, "administrative_assignment",
                "observed_current", AffiliationIdentityRole: administrativeServiceIds.Contains(position.OrganizationId)
                    ? AffiliationIdentityRole.Reference : null));
        }

        foreach (var link in snapshot.Hierarchy)
        {
            var type = link.IsDirectoryGrouping ? "DIRECTORY_GROUPING" : "PART_OF";
            observations.Add(new RelationshipObservation(
                new ObservationEvidence($"dila:hierarchy:{link.ChildId}:{link.ParentId}", link.Locator, "official_record",
                    edition, []), link.ChildId, link.ParentId, type));
        }

        return new ObservationSnapshot(SourceKey,
            new ObservationDocument(document.ExternalId, $"{MappingVersion}:{document.Filename}", document.Producer, document.Title,
                document.Url, document.License, collected, edition, document.Sha256),
            observations, snapshot.Received, snapshot.Rejected,
            new Dictionary<string, int> { ["organization"] = 1_000, ["position"] = 1, ["relationship"] = 1 });
    }

    private static string[] RegistryIdentifiers(DilaOrganization organization)
    {
        List<string> identifiers = [];
        if (organization.Siren is not null)
        {
            identifiers.Add($"siren:{organization.Siren}");
        }

        if (organization.Siret is not null)
        {
            identifiers.Add($"siret:{organization.Siret}");
        }

        return identifiers.ToArray();
    }
}
