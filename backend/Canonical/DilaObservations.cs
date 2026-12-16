using System.Globalization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class DilaObservations(DilaConnector connector, SnapshotStore store, NpgsqlDataSource dataSource)
{
    internal const string MappingVersion = "rules:2:";

    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["organization"] = 1_000,
        ["position"] = 1,
        ["relationship"] = 1
    };

    internal async Task<SnapshotResult?> ImportAsync(CancellationToken token, DateTimeOffset? modifiedSince = null)
    {
        if (await connector.ReadIfChangedAsync(modifiedSince, token) is not { } download)
            return null;

        return await store.AcceptAsync(Map(download.Snapshot, download.LastModified), token);
    }

    internal async Task<SnapshotResult?> ImportAttachmentsAsync(DateOnly edition, CancellationToken token)
    {
        // Check the stock before requesting an edition. No personal data is sent to the provider.
        await using var db = dataSource.CreateConnection();
        var scope = FormattableString.Invariant($"attachments:{edition:yyyyMMdd}");
        var stored = await db.QuerySingleOrDefaultAsync<(Guid? Batch, long Revision, bool Withdrawn, string? Pending)>(
            new CommandDefinition("""
                SELECT b.id, b.revision, w.id IS NOT NULL, legacy.sha256
                FROM ingestion.batch b
                LEFT JOIN ingestion.withdrawn_document w ON w.id = b.document_id
                LEFT JOIN ingestion.incomplete_identifier_register legacy ON legacy.batch_id = b.id
                WHERE b.source = @source AND b.publication_scope IN (@scope, @scope || ':identifiers')
                ORDER BY b.revision DESC LIMIT 1
                """, new { source = DilaConnector.Source, scope }, cancellationToken: token));
        if (stored.Batch.HasValue && (stored.Withdrawn || stored.Pending is null))
            return new SnapshotResult(stored.Batch, stored.Revision, stored.Withdrawn ? "withdrawn" : "unchanged", 0);

        if (stored.Pending is null && !await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT true
            FROM knowledge.identity_candidate c
            JOIN ingestion.assignment_proof act ON act.observation_id = c.decision_observation_id
            JOIN read_model.projected_position p ON p.observation_id = c.claim_observation_id
            JOIN read_model.projected_identity org ON org.entity_id = p.organization_id
            WHERE (c.method, c.rule_version) = ('nominal_document', 3) AND c.state <> 'superseded'
              AND org.source = @source AND act.institution IS NOT NULL
              AND NOT EXISTS (SELECT FROM knowledge.assignment_context(c.claim_observation_id, act.institution))
            LIMIT 1
            """, new { source = DilaConnector.Source }, cancellationToken: token)))
            return null;

        var (document, attachments) = await connector.ReadAttachmentsAsync(edition, token);
        if (stored.Pending is not null)
        {
            // Complete the earlier receipt without restating its parent relationships.
            if (document.Sha256 != stored.Pending)
                throw new InvalidDataException("L’empreinte de l’édition DILA à compléter a changé.");
            scope += ":identifiers";
        }

        var rows = new List<Observation>(attachments.Count);
        foreach (var item in attachments)
        {
            if (stored.Pending is not null && item.AlternateKey is null)
                continue;
            var id = item.ParentKey is null ? $"identifier:{document.Sha256}:{item.OfficeKey}"
                : $"attachment:{document.Sha256}:{item.OfficeKey}:{item.ParentKey}";
            rows.Add(new InstitutionalAttachmentObservation(
                new(id, item.Locator, "official_record", edition, [],
                    WithdrawalAliases: [item.OfficeKey, item.ParentKey ?? item.AlternateKey!]),
                item.OfficeKey, item.AlternateKey, item.OfficeName, item.ParentKey, item.Institution, item.UpdatedOn));
        }
        if (rows.Count == 0 && stored.Pending is null)
            return null;

        var snapshot = new ObservationSnapshot(DilaConnector.Source,
            new(document.ExternalId, "rules:3:" + document.Filename, document.Producer, document.Title,
                document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
                edition, document.Sha256), rows, rows.Count, 0, new Dictionary<string, int>())
        { Overlapping = true };
        return await store.AcceptAsync(snapshot, token, scope: scope);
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
            observations, snapshot.Received, snapshot.Rejected, MinimumCoverage)
        { AssignmentProofs = OfficialAppointments.Directory(observations) };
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
