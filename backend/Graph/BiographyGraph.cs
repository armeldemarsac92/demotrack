using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static readonly string[] BiographySources = [BiographyConnector.Source, EcologieBiographyConnector.Source, BercyBiographyConnector.Source];

    public async Task WriteBiographyAsync(string source, string runId, BiographyProfile profile, CancellationToken token)
    {
        var document = profile.Document;
        var personId = $"biographies:person:{profile.Id}";
        var identities = source == EcologieBiographyConnector.Source
            ? await ResolveEcologiePositionsAsync(profile, personId, token) : [];
        await WriteOwnedAsync(runId, document.Id,
            """
            WITH EXISTS {
                MATCH (tombstone:Withdrawal {id: $personId}) WHERE tombstone.purgedAt IS NOT NULL
            } AS purged
            MERGE (document:SourceDocument {id: $documentId})
            ON CREATE SET document += CASE WHEN purged THEN {} ELSE $properties END, document.connector = $source
            SET document += $discoveryKeys
            WITH document WHERE NOT purged
            SET document.updatedAt = $updatedAt
            WITH document
            MERGE (person:Person {id: $personId})
            ON CREATE SET person.name = $name, person.searchName = $name,
                person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
            MERGE (person)-[identity:SUPPORTED_BY]->(document)
            SET identity.name = $name
            WITH person, document
            UNWIND $rows AS row
            CALL (person, row) {
                MATCH (person)-[:HELD]->(known:Position {id: row.id})
                WHERE size(row.roleWideWithdrawals) > 0
                SET known.biographyWithdrawalKeys = row.roleWideWithdrawals
            }
            CALL (person, row) {
                UNWIND [row.id] + row.aliases + row.legacyWithdrawals + row.roleWideWithdrawals AS id
                MATCH (tombstone:Withdrawal {id: id})
                WHERE row.groupId IS NOT NULL AND (tombstone.biographyGroupId IS NULL OR tombstone.biographyGroupId = row.groupId)
                    AND ((tombstone.purgedAt IS NOT NULL AND id IN [row.id] + row.aliases + row.legacyWithdrawals)
                        OR (id IN row.roleWideWithdrawals AND coalesce(tombstone.biographyRoleWide, true)))
                SET tombstone.biographyGroupId = row.groupId,
                    tombstone.biographyStable = coalesce(tombstone.biographyStable, true),
                    tombstone.biographyRoleWide = coalesce(tombstone.biographyRoleWide, id IN row.roleWideWithdrawals),
                    tombstone.biographyWithdrawalKeys = row.roleWideWithdrawals,
                    tombstone.biographyPeriods = reduce(periods = coalesce(tombstone.biographyPeriods, []), period IN row.periods |
                        CASE WHEN period IN periods THEN periods ELSE periods + period END)
                MERGE (person)-[:WITHDRAWN_BIOGRAPHY_POSITION]->(tombstone)
                WITH person, row, tombstone, id
                MATCH (person)-[:HELD]->(known:Position {id: row.id})
                WHERE id <> row.id AND NOT tombstone.biographyRoleWide
                SET known.biographyAliases = CASE WHEN id IN coalesce(known.biographyAliases, []) THEN known.biographyAliases
                    ELSE coalesce(known.biographyAliases, []) + id END
            }
            WITH person, document, row
            WHERE none(id IN [row.id, row.legacyId] + row.aliases + row.legacyWithdrawals WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                AND none(id IN row.roleWideWithdrawals WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE coalesce(tombstone.biographyRoleWide, true)
                })
                AND none(id IN row.unattributedWithdrawals WHERE EXISTS {
                    MATCH (:Withdrawal {id: id})
                })
            MERGE (organization:Organization {id: row.organizationId})
            MERGE (record:OrganizationRecord {id: organization.id + ':' + document.id})
            SET record.organizationId = organization.id, record.documentId = document.id,
                record.name = row.organization, record.searchName = row.organization, record.type = row.organizationType
            MERGE (organization)-[:DESCRIBED_BY]->(record)
            MERGE (record)-[recordProof:SUPPORTED_BY {positionId: row.id}]->(document)
            SET recordProof.locator = row.locator, recordProof.nature = 'institutional-biography'
            SET recordProof.attestedSiren = row.attestedSiren, recordProof.documentaryDesignations = row.documentaryDesignations
            FOREACH (reference IN row.organizationProofs |
                MERGE (evidence:SourceDocument {id: reference.id})
                ON CREATE SET evidence += reference.properties
                ON MATCH SET evidence.title = reference.properties.title
                MERGE (record)-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: row.id}]->(evidence)
                SET identifier.locator = reference.locator, identifier.nature = reference.nature,
                    identifier.recordUrl = reference.recordUrl, identifier.observedOrganizationOn = reference.observedOrganizationOn
            )
            MERGE (position:Position {id: row.id})
            ON CREATE SET position.status = 'documented', position.sector = row.sector, position.kind = row.kind,
                position.legacyId = row.legacyId
            FOREACH (_ IN CASE WHEN row.groupId IS NULL THEN [] ELSE [1] END |
                SET position.biographyGroupId = row.groupId, position.biographyAliases = row.aliases,
                    position.biographyPeriods = row.periods, position.biographyWithdrawalKeys = row.roleWideWithdrawals
                REMOVE position.legacyId, position.previousId)
            WITH person, document, row, position, organization
            CALL (position, row) {
                UNWIND row.references AS id
                MATCH (reference:SourceDocument {id: id, connector: $source})
                MERGE (position)-[:CITES_BIOGRAPHY_NOTICE]->(reference)
            }
            MERGE (person)-[:HELD]->(position)
            MERGE (position)-[:AT {documentId: document.id}]->(organization)
            MERGE (position)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator, proof.nature = 'institutional-biography', proof.title = row.title,
                proof.startDate = row.startDate, proof.endDate = row.endDate, proof.sector = row.sector,
                proof.excerpt = row.excerpt
            """,
            new Dictionary<string, object?>
            {
                ["personId"] = personId, ["name"] = $"{profile.GivenName} {profile.FamilyName}",
                ["properties"] = SourceDocumentProperties(document),
                ["discoveryKeys"] = source == BercyBiographyConnector.Source ? new Dictionary<string, object?>
                {
                    ["bercyPublicationKey"] = BercyBiographyConnector.PublicationKey(document.ExternalId),
                    ["bercyPermalinkKey"] = BercyBiographyConnector.PermalinkKey(document.Url)
                } : new Dictionary<string, object?>(),
                ["updatedAt"] = profile.UpdatedAt,
                ["rows"] = profile.Positions.Select(position =>
                {
                    var identity = identities.GetValueOrDefault(position.Id);
                    return new Dictionary<string, object?>
                    {
                        ["id"] = identity?.Id ?? $"biographies:position:{profile.Id}:{position.Id}",
                        ["legacyId"] = identity is not null || position.LegacyId is null ? null : $"biographies:position:{profile.Id}:{position.LegacyId}",
                        ["groupId"] = identity?.GroupId, ["aliases"] = identity?.Aliases ?? [],
                        ["periods"] = identity?.Periods ?? [], ["references"] = identity?.References ?? [],
                        ["legacyWithdrawals"] = identity?.LegacyWithdrawals ?? [],
                        ["roleWideWithdrawals"] = identity?.RoleWideWithdrawals ?? [],
                        ["unattributedWithdrawals"] = identity?.UnattributedWithdrawals ?? [],
                        ["organizationId"] = $"biographies:org:{profile.Id}:{position.OrganizationId}",
                        ["organization"] = position.OrganizationName, ["organizationType"] = position.OrganizationType,
                        ["title"] = position.Title, ["sector"] = position.Sector, ["startDate"] = position.StartsAt,
                        ["endDate"] = position.EndsAt, ["locator"] = position.Locator,
                        ["excerpt"] = position.Excerpt, ["kind"] = position.Kind,
                        ["attestedSiren"] = position.OrganizationAttestation?.Siren,
                        ["documentaryDesignations"] = position.OrganizationAttestation?.DocumentaryDesignations,
                        ["organizationProofs"] = position.OrganizationAttestation?.Sources.Select(evidence =>
                            new Dictionary<string, object?>
                            {
                                ["id"] = evidence.Document.Id, ["properties"] = SourceDocumentProperties(evidence.Document),
                                ["locator"] = evidence.Locator, ["nature"] = evidence.Nature, ["recordUrl"] = evidence.RecordUrl,
                                ["observedOrganizationOn"] = evidence.ObservedOrganizationOn
                            }).ToArray() ?? [],
                    };
                }).ToArray()
            }, token, source, allowEmpty: true);
    }

    public async Task ValidateBercySnapshotAsync(string? acceptedDocumentId, IReadOnlyList<BiographyProfile> profiles,
        CancellationToken token)
    {
        var names = profiles.ToDictionary(profile => $"biographies:person:{profile.Id}",
            profile => $"{profile.GivenName} {profile.FamilyName}");
        var publications = profiles.ToDictionary(profile => BercyBiographyConnector.PermalinkKey(profile.Document.Url),
            profile => BercyBiographyConnector.PublicationKey(profile.Document.ExternalId));
        var urls = profiles.SelectMany(profile => new[] { profile.Document.Url.TrimEnd('/'),
            profile.Document.Url.TrimEnd('/') + "/" }).ToArray();
        var rows = await ExecuteAsync(
            """
            MATCH (collection:SourceDocument {id: $acceptedDocumentId})-[:HAS_BIOGRAPHY_NOTICE]->(notice:SourceDocument)
            RETURN 'previous' AS kind, notice.bercyPublicationKey AS publicationKey, notice.externalId AS externalId,
                null AS permalinkKey, null AS name, null AS personId, null AS url
            UNION ALL
            MATCH (notice:SourceDocument {connector: $source})
            WHERE notice.bercyPermalinkKey IN $permalinkKeys OR notice.url IN $urls
            RETURN 'permalink' AS kind, notice.bercyPublicationKey AS publicationKey, notice.externalId AS externalId,
                notice.bercyPermalinkKey AS permalinkKey, null AS name, null AS personId, notice.url AS url
            UNION ALL
            UNWIND $personIds AS personId
            MATCH (person:Person {id: personId})
            RETURN 'subject' AS kind, null AS publicationKey, null AS externalId, null AS permalinkKey,
                person.name AS name, personId, null AS url
            """, new { acceptedDocumentId, source = BercyBiographyConnector.Source, permalinkKeys = publications.Keys.ToArray(),
                urls, personIds = names.Keys.ToArray() }, write: false, token);
        var received = publications.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var publicationKey = row["publicationKey"] as string ?? (row["externalId"] is string externalId
                ? BercyBiographyConnector.PublicationKey(externalId) : null);
            switch ((string)row["kind"])
            {
                case "previous" when publicationKey is null || !received.Contains(publicationKey):
                    throw new InvalidDataException("Le flux de Bercy ne permet plus de vérifier une nomination de la photographie acceptée.");
                case "permalink" when publications[row["permalinkKey"] as string ??
                    BercyBiographyConnector.PermalinkKey((string)row["url"])] != publicationKey:
                    throw new InvalidDataException("Un lien de nomination de Bercy a changé d’identifiant de publication.");
                case "subject" when !JorfAppointmentEvidence.SameName((string)row["name"], names[(string)row["personId"]]):
                    throw new InvalidDataException("Le sujet d’un communiqué de nomination a changé sous le même identifiant.");
            }
        }
    }

    public async Task<bool> WouldLoseBiographyPositionsAsync(string source, string[] emptyProfiles, CancellationToken token)
    {
        if (emptyProfiles.Length == 0)
            return false;

        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState {id: $source})
            UNWIND $personIds AS personId
            MATCH (person:Person {id: personId})-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document:SourceDocument)
            MATCH (position)-[relation:AT]->(organization:Organization)
            WHERE document.id IN state.currentDocumentIds AND {{VisiblePosition}}
            RETURN personId LIMIT 1
            """, new { source, personIds = emptyProfiles.Select(id => $"biographies:person:{id}").ToArray() }, write: false, token);
        return rows.Count > 0;
    }

    public async Task WriteBiographyCollectionAsync(string source, string runId, SourceDocument collection,
        IReadOnlyList<BiographyProfile> profiles, CancellationToken token)
    {
        await WriteDocumentAsync(source, runId, collection, token);
        if (profiles.Count == 0)
        {
            return;
        }

        await WriteOwnedAsync(runId, collection.Id,
            """
            MATCH (collection:SourceDocument {id: $documentId, connector: $source})
            MATCH (notice:SourceDocument {connector: $source})
            WHERE notice.id IN $noticeIds
            WITH collection, collect(notice) AS notices
            WHERE size(notices) = size($noticeIds)
            UNWIND notices AS notice
            MERGE (collection)-[:HAS_BIOGRAPHY_NOTICE]->(notice)
            """,
            new Dictionary<string, object?>
            {
                ["noticeIds"] = profiles.Select(profile => profile.Document.Id).ToArray()
            }, token, source);
    }

    public Task AcceptBiographySnapshotAsync(string source, string runId, SourceDocument document, BiographyCollection collection,
        bool unchanged, string now, CancellationToken token) =>
        AcceptSnapshotAsync(source, runId, document, unchanged, now,
            null, collection.Profiles.Sum(profile => profile.Positions.Count), new Dictionary<string, object?>
            {
                ["received"] = collection.Received, ["valid"] = collection.Profiles.Count, ["rejected"] = 0,
                ["excluded"] = collection.Received - collection.Profiles.Count, ["unresolved"] = 0, ["duplicates"] = 0
            }, token, records: collection.Profiles.Count, collectionVersion: document.Sha256);
}
