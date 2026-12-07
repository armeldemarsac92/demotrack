using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string InstitutionalMandateProof => $$"""
        position:Mandate AND proof.nature = 'parliamentary-record' AND proof.externalId = position.externalId
        AND person.id = document.connector + ':person:' + person.externalId
        AND organization.id = document.connector + ':org:' + record.externalId
        AND position.id = document.connector + ':position:' + position.externalId + ':' + record.externalId + ':' + person.externalId
        AND recordProof.nature = 'parliamentary-record' AND recordProof.externalId = record.externalId
        AND CASE document.connector
            WHEN 'assemblee' THEN document.url = '{{AssembleeConnector.ExportUrl}}'
                AND proof.locator STARTS WITH 'json/acteur/' + person.externalId + '.json#$.acteur.mandats.mandat'
                AND recordProof.locator = 'json/organe/' + record.externalId + '.json#$.organe'
                AND EXISTS {
                    MATCH (person)-[identity:SUPPORTED_BY]->(document)
                    WHERE identity.locator = 'json/acteur/' + person.externalId + '.json#$.acteur.etatCivil.ident'
                }
            ELSE document.url = '{{SenatConnector.ExportUrl}}'
                AND proof.sourceStatus IN ['ACTIF', 'ANCIEN']
                AND proof.locator STARTS WITH 'export_sens.sql#L'
                AND proof.locator ENDS WITH ' (' + position.externalId + ')'
                AND recordProof.locator STARTS WITH 'export_sens.sql#'
                AND EXISTS {
                    MATCH (person)-[identity:SUPPORTED_BY]->(document)
                    WHERE identity.locator STARTS WITH 'export_sens.sql#L'
                        AND identity.locator ENDS WITH ' (sen:' + person.externalId + ')'
                }
        END
        """;

    private static string InstitutionalPositionProof => $$"""
        CASE
            WHEN document.connector IN ['assemblee', 'senat'] THEN {{InstitutionalMandateProof}}
            WHEN document.connector = 'dila' THEN person.id STARTS WITH 'dila:person:' AND position.status = 'observed'
                AND proof.nature = 'observed'
                AND position.id = 'dila:position:' + substring(person.id, size('dila:person:'))
                AND organization.id = 'dila:org:' + record.externalId
                AND proof.locator STARTS WITH '/service/' AND proof.locator CONTAINS '/affectation_personne/'
                AND proof.locator ENDS WITH ' (service ' + record.externalId + ')'
            ELSE document.connector IN $biographySources AND proof.nature = 'institutional-biography'
                AND coalesce(proof.sector, position.sector) = 'public'
                AND recordProof.positionId = position.id AND recordProof.nature = 'institutional-biography'
                AND recordProof.locator = proof.locator
        END
        """;

    private Task<Dictionary<string, object?>[]> SearchInstitutionalCareersAsync(string query, int skip, int limit,
        CancellationToken token, string? organizationId, CareerSearchFilters? filters) =>
        MapsAsync(
            $$"""
            {{ActiveSnapshot}}
            WHERE state.id = document.connector AND NOT coalesce(state.internalOnly, false) AND document.imported
                AND (document.connector IN ['assemblee', 'senat', 'dila'] OR document.connector IN $biographySources)
                AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
                AND ($source IS NULL OR document.connector = $source
                    OR ($source = 'biographies' AND document.connector IN $biographySources))
            WITH DISTINCT document
            MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
            WHERE trim(proof.locator) <> '' AND NOT coalesce(position.dateConflict, false)
                AND NOT coalesce(proof.dateConflict, false) AND coalesce(position.status, '') <> 'planned'
            MATCH (position)-[relation:AT]->(organization:Organization)
                -[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{VisiblePosition}} AND {{InstitutionalPositionProof}}
                AND NOT coalesce(record.isDirectory, false) AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                AND ($organizationId IS NULL OR organization.id = $organizationId)
            WITH DISTINCT person, position, proof, document, organization, record
            OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
            WITH person, position, proof, document, organization, record, coalesce(nameProof.name, person.name) AS name,
                trim(coalesce(proof.title, position.title)) AS title, coalesce(proof.sector, position.sector) AS sector,
                coalesce({{CareerRoleKind("position")}}, CASE WHEN document.connector = 'dila' THEN 'assignment' END) AS kind,
                coalesce(proof.startDate, position.startDate) AS startDate,
                coalesce(proof.endDate, position.endDate) AS endDate, document.collectedAt AS observedAt,
                CASE document.connector
                    WHEN 'assemblee' THEN coalesce(document.exportLastModified, document.publishedAt)
                    WHEN 'senat' THEN document.publishedAt
                    WHEN 'dila' THEN document.publishedAt
                    ELSE document.collectedAt
                END AS snapshotAt
            WITH *, document.connector = 'dila' OR (document.connector = 'senat' AND proof.sourceStatus = 'ACTIF')
                OR (document.connector = 'assemblee' AND startDate IS NOT NULL AND endDate IS NULL) AS observedInOffice,
                coalesce(snapshotAt, observedAt) AS cutoff
            WHERE toLower(normalize(name)) CONTAINS $query AND title <> '' AND trim(record.name) <> ''
                AND (startDate IS NULL OR {{LatestPossibleDay("startDate")}} <= date(left(cutoff, 10)))
                AND ($sector IS NULL OR sector = $sector)
                AND ($roleKind IS NULL OR kind = $roleKind)
                AND ($proofNature IS NULL OR proof.nature = $proofNature)
                AND ($fromYear IS NULL OR ($fromYear <= toInteger(left(cutoff, 4)) AND toInteger(left(coalesce(endDate,
                    CASE WHEN observedInOffice THEN snapshotAt END, startDate), 4)) >= $fromYear))
                AND ($toYear IS NULL OR toInteger(left(coalesce(startDate, CASE WHEN observedInOffice THEN snapshotAt END,
                    endDate), 4)) <= $toYear)
            ORDER BY startDate IS NULL, startDate DESC, observedAt DESC, position.id, record.id, proof.locator, name
            WITH person, organization, toLower(normalize(title)) AS functionTitle,
                head(collect({position: position, proof: proof, document: document, record: record, organization: organization,
                    name: name, title: title, sector: sector, kind: kind, startDate: startDate, endDate: endDate,
                    observedAt: observedAt})) AS role
            ORDER BY role.startDate IS NULL, role.startDate DESC, role.observedAt DESC, role.position.id
            WITH person, min(role.name) AS name, collect(role)[0..2] AS roles
            WHERE size(roles) = 2
            ORDER BY toLower(name), person.id SKIP $skip LIMIT $limit
            UNWIND roles AS entry
            WITH person, name, entry.position AS position, entry.proof AS proof, entry.document AS document,
                entry.record AS record, entry.organization AS organization, entry
            WITH person, name, position { .id, .status, title: entry.title, sector: entry.sector, kind: entry.kind, relationType: 'held',
                startDate: entry.startDate, endDate: entry.endDate, observedAt: entry.observedAt,
                startPrecision: CASE size(entry.startDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' WHEN 19 THEN 'second' END,
                endPrecision: CASE size(entry.endDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' WHEN 19 THEN 'second' END,
                organization: {{OrganizationEntity}}, sources: [{{PositionEvidence}}] } AS role
            ORDER BY role.startDate IS NULL, role.startDate DESC, role.observedAt DESC, role.id
            WITH person, name, collect(role) AS positions
            RETURN person { .id, name: name, kind: 'person', positions: positions,
                sources: reduce(sources = [], role IN positions | sources + role.sources) } AS data
            ORDER BY toLower(data.name), data.id
            """, new
            {
                query = query.Normalize(), skip, limit, organizationId, source = filters?.Source,
                sector = filters?.Sector, roleKind = filters?.RoleKind, proofNature = filters?.ProofNature,
                fromYear = filters?.FromYear, toYear = filters?.ToYear, biographySources = BiographySources
            }, token);
}
