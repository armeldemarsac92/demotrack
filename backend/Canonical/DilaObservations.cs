using System.Globalization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical;

internal sealed class DilaObservations(DilaConnector connector, SnapshotStore store)
{
    internal const string MappingVersion = "rules:2:";

    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["organization"] = 1_000,
        ["position"] = 1,
        ["relationship"] = 1
    };

    internal static void Register(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(DilaConnector.Source, client =>
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)"))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddSingleton<DilaConnector>();
        services.TryAddSingleton<SnapshotStore>();
        services.AddSingleton<DilaObservations>();
    }

    internal async Task<SnapshotResult?> ImportAsync(CancellationToken token, DateTimeOffset? modifiedSince = null)
    {
        if (await connector.ReadIfChangedAsync(modifiedSince, token) is not { } download)
            return null;

        return await store.AcceptAsync(Map(download.Snapshot, download.LastModified), token);
    }

    internal static ObservationSnapshot Map(DilaSnapshot snapshot, DateTimeOffset? providerUpdatedAt = null)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        var edition = DateOnly.ParseExact(document.PublishedAt!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var observations = new List<Observation>(
            snapshot.Organizations.Count + snapshot.Positions.Count * 2 + snapshot.Hierarchy.Count);

        var services = snapshot.Organizations.Where(o => !o.IsDirectory).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var organization in snapshot.Organizations)
        {
            observations.Add(new OrganizationObservation(
                new ObservationEvidence(organization.Id, organization.Locator, "official_record", edition,
                    organization.RecordUrl is { } url ? [url] : []),
                organization.Id, organization.Name, organization.IsDirectory ? "directory_group" : "administrative_service",
                "public", organization.Type, organization.FormerNames, RegistryIdentifiers(organization),
                organization.InvalidSiret, Acronym: organization.Acronym, Mission: organization.Mission,
                Website: organization.Website));
        }

        foreach (var position in snapshot.Positions)
        {
            var evidence = new ObservationEvidence(position.Id, position.Locator, "official_record", edition,
                position.OfficialReferences);
            observations.Add(new PersonObservation(
                evidence with { ExternalId = position.PersonId, SourceRecordId = position.Id },
                position.PersonId, position.GivenName, position.FamilyName));
            observations.Add(new PositionObservation(evidence, position.PersonId, position.OrganizationId,
                position.Title, "administrative_assignment", "observed_current",
                AffiliationReference: services.Contains(position.OrganizationId)));
        }

        foreach (var link in snapshot.Hierarchy)
        {
            observations.Add(new RelationshipObservation(
                new ObservationEvidence($"dila:hierarchy:{link.ChildId}:{link.ParentId}", link.Locator, "official_record",
                    edition, []), link.ChildId, link.ParentId, link.IsDirectoryGrouping ? "DIRECTORY_GROUPING" : "PART_OF"));
        }

        return new ObservationSnapshot(DilaConnector.Source,
            new ObservationDocument(document.ExternalId, MappingVersion + document.Filename, document.Producer, document.Title,
                document.Url, document.License, collected, edition, document.Sha256, providerUpdatedAt),
            observations, snapshot.Received, snapshot.Rejected, MinimumCoverage);
    }

    private static string[] RegistryIdentifiers(DilaOrganization organization)
    {
        List<string> identifiers = [];
        if (organization.Siren is not null)
            identifiers.Add($"siren:{organization.Siren}");
        if (organization.Siret is not null)
            identifiers.Add($"siret:{organization.Siret}");
        return identifiers.ToArray();
    }
}
