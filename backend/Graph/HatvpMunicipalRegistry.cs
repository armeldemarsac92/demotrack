using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record HatvpMunicipalMandate(string PositionId, string DocumentId, string Code, string Name, DateOnly StartsOn);

internal sealed partial class GraphStore
{
    private static string CurrentHatvpMunicipalMandate => $$"""
        MATCH (document:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
        WHERE NOT coalesce(hatvp.internalOnly, false) AND NOT coalesce(document.internalOnly, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        MATCH (person:Person)-[:HELD]->(position:Position {kind: 'public_mandate', sector: 'public'})
            -[roleProof:SUPPORTED_BY]->(document)
        MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)
            -[recordProof:SUPPORTED_BY {positionId: position.id}]->(document)
        MATCH (position)-[:DECLARED_IN]->(declaration:Declaration)-[filing:SUPPORTED_BY]->(document)
        WHERE record.documentId = document.id AND record.municipalityCode IS NOT NULL
            AND recordProof.locator = filing.locator + '/general/organe/labelOrgane'
            AND roleProof.locator = filing.locator + '/general/qualiteDeclarant'
            AND position.startPrecision = 'day' AND position.startDate >= $geographyDate
            AND position.startDate <= left(filing.filedAt, 10)
            AND NOT coalesce(position.dateConflict, false) AND {{VisiblePosition}}
            AND none(id IN [record.id, '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version]
                WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    public async Task<HatvpMunicipalMandate[]> HatvpMunicipalMandatesDueAsync(int limit, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync($$"""
            MATCH (hatvp:SourceState {id: 'hatvp'})
            {{CurrentHatvpMunicipalMandate}}
            OPTIONAL MATCH (check:SyncCheck {source: '{{HatvpMunicipalRegistryConnector.Source}}:' + position.id})
            WITH * WHERE check IS NULL OR check.documentId <> document.id OR datetime(check.nextCheckAt) <= datetime($now)
            RETURN DISTINCT position.id AS positionId, document.id AS documentId, record.municipalityCode AS code,
                record.name AS name, position.startDate AS startsOn, check.checkedAt AS lastChecked
            ORDER BY lastChecked IS NOT NULL, lastChecked, code, positionId LIMIT $limit
            """, new { limit, now, geographyDate = HatvpMunicipalRegistryConnector.GeographyDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            write: false, token);
        return rows.Select(row => new HatvpMunicipalMandate((string)row["positionId"], (string)row["documentId"],
            (string)row["code"], (string)row["name"],
            DateOnly.ParseExact((string)row["startsOn"], "yyyy-MM-dd", CultureInfo.InvariantCulture))).ToArray();
    }

    public async Task RecordHatvpMunicipalCheckAsync(HatvpMunicipalMandate mandate, BiographyOrganizationAttestation? attestation,
        DateTimeOffset started, DateTimeOffset finished, CancellationToken token)
    {
        await ExecuteAsync($$"""
            MATCH (hatvp:SourceState {id: 'hatvp'})
            SET hatvp.lockVersion = coalesce(hatvp.lockVersion, 0) + 1
            WITH hatvp WHERE hatvp.currentDocumentId = $documentId
            {{CurrentHatvpMunicipalMandate}}
            WITH * WHERE position.id = $positionId AND position.startDate = $startsOn
                AND record.municipalityCode = $code AND record.name = $name
            MERGE (check:SyncCheck {source: '{{HatvpMunicipalRegistryConnector.Source}}:' + position.id})
            SET check.lockVersion = coalesce(check.lockVersion, 0) + 1
            WITH * WHERE check.checkedAt IS NULL OR datetime(check.checkedAt) <= datetime($started)
            WITH *, $siren IS NOT NULL AND coalesce(recordProof.attestedSiren, '') <> $siren AS requestRegistry
            MERGE (check)-[:CHECKS_MANDATE]->(position)
            SET check.documentId = document.id, check.municipalityCode = $code, check.checkedAt = $finished,
                check.nextCheckAt = $nextCheckAt, check.startsOn = $startsOn, check.siren = $siren,
                check.status = CASE WHEN $siren IS NOT NULL THEN 'corroborated' ELSE 'unconfirmed' END,
                recordProof.attestedSiren = $siren,
                recordProof.municipalCheckedAt = CASE WHEN $siren IS NOT NULL THEN $finished END
            WITH record, position, check, requestRegistry
            CALL (record, position) {
                MATCH (record)-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: position.id}]->(:SourceDocument)
                WHERE identifier.nature IN ['municipal-archive', 'municipal-geography', 'municipal-current']
                DELETE identifier
            }
            FOREACH (reference IN $sources |
                MERGE (evidence:SourceDocument {id: reference.id})
                ON CREATE SET evidence += reference.properties
                MERGE (record)-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: position.id}]->(evidence)
                SET identifier.locator = reference.locator, identifier.nature = reference.nature,
                    identifier.recordUrl = reference.recordUrl, identifier.checkedAt = reference.checkedAt
            )
            FOREACH (_ IN CASE WHEN requestRegistry THEN [1] ELSE [] END |
                MERGE (schedule:SourceSchedule {id: 'entreprises'})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
                    schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            RETURN check.status
            """, new
        {
            positionId = mandate.PositionId, documentId = mandate.DocumentId, code = mandate.Code, name = mandate.Name,
            startsOn = mandate.StartsOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            geographyDate = HatvpMunicipalRegistryConnector.GeographyDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            started = started.ToString("O"), finished = finished.ToString("O"), nextCheckAt = finished.AddDays(30).ToString("O"),
            siren = attestation?.Siren,
            sources = attestation?.Sources.Select(evidence => new Dictionary<string, object?>
            {
                ["id"] = evidence.Document.Id, ["properties"] = SourceDocumentProperties(evidence.Document),
                ["locator"] = evidence.Locator, ["nature"] = evidence.Nature, ["recordUrl"] = evidence.RecordUrl,
                ["checkedAt"] = evidence.Nature == "municipal-current" ? evidence.Document.CollectedAt : null
            }).ToArray() ?? []
        }, write: true, token);
    }
}
