using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public Task<Dictionary<string, object?>[]> DeclaredCollaborationsAsync(string id, int skip, int limit, CancellationToken token) =>
        ReadDeclaredCollaborationsAsync(id, null, skip, limit, token);

    public Task<Dictionary<string, object?>[]> SearchDeclaredCollaborationsAsync(string query, int skip, int limit, CancellationToken token) =>
        ReadDeclaredCollaborationsAsync(null, query.Normalize(), skip, limit, token);

    private static string DeclaredCollaborationCandidates => $$"""
        MATCH (hatvp:SourceState {id: 'hatvp'})
        WHERE NOT coalesce(hatvp.internalOnly, false)
        MATCH (:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
            <-[:SUPPORTED_BY]-(role:Position {kind: 'professional'})<-[:HELD]-(declarant:Person)
        WHERE {{HatvpParliamentaryEmploymentTitle("role.title")}}
        WITH DISTINCT declarant
        """;

    private static string DeputyDeclaredCollaborationCandidates => $$"""
        {{CurrentParliamentaryMandateDocuments}}
        MATCH (:Person {id: $deputyId})-[identity:SUPPORTED_BY]->(export)
        MATCH (hatvp:SourceState {id: 'hatvp'})
        WHERE NOT coalesce(hatvp.internalOnly, false)
        MATCH (record:OrganizationRecord {documentId: hatvp.currentDocumentId})<-[:DESCRIBED_BY]-(organization:Organization)
        WHERE record.type = 'Organisme déclaré'
            AND {{DeclaredParliamentaryEmployerNameKey("record.name")}} = {{ParliamentaryPersonNameKey("identity.name")}}
        MATCH (organization)<-[:AT]-(role:Position {kind: 'professional'})<-[:HELD]-(declarant:Person)
        WHERE {{HatvpParliamentaryEmploymentTitle("role.title")}}
        WITH DISTINCT declarant
        """;

    private static string DeclaredCollaborationRows(bool forDeputy, bool shared = false) => $$"""
            {{(forDeputy ? DeputyDeclaredCollaborationCandidates : DeclaredCollaborationCandidates)}}
            {{(shared ? "WHERE declarant.id IN $declarants" : "")}}
            MATCH (declarant)<-[:OBSERVED_IDENTITY]-(:IdentityLink {active: true})<-[:RESOLVED_FROM]-(target:CanonicalPerson)
            WITH DISTINCT target
            {{CanonicalIdentityForTargets}}
            WITH members, excludedPositions, corroboratedMandates, canonical {.id, name: name, kind: 'person'} AS collaborator
            CALL (members, excludedPositions, corroboratedMandates, collaborator) {
                {{CanonicalCareerRoles()}}
                WITH * WHERE employer IS NOT NULL AND ($deputyId IS NULL OR employer.id = $deputyId)
                    AND ($query IS NULL OR toLower(normalize(collaborator.name)) CONTAINS $query
                        OR {{ParliamentaryPersonNameKey("employer.name")}} CONTAINS {{ParliamentaryPersonNameKey("$query")}})
                {{PersonCareerData("careerSources", "sector", resolveEmployer: true, occupant: "collaborator")}}
                RETURN data {.*, relationType: 'declared-parliamentary-collaboration'} AS data
            }
            """;

    private Task<Dictionary<string, object?>[]> ReadDeclaredCollaborationsAsync(string? deputyId, string? query,
        int skip, int limit, CancellationToken token) =>
        MapsAsync($$"""
            {{DeclaredCollaborationRows(deputyId is not null)}}
            {{PersonCareerPage}}
            """, new { deputyId, query, id = (string?)null, skip, limit }, token);

    private static string EmploymentDatePrecision(string value) => $$"""
        CASE size({{value}}) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' WHEN 19 THEN 'second' END
        """;

    private static string ParliamentaryPersonNameKey(string expression) =>
        $"replace(toLower(normalize(trim({expression}))), '-', ' ')";

    // Some professional filings put the capacity of the employer after the name.
    private static string DeclaredParliamentaryEmployerNameKey(string expression)
    {
        const string suffix = " - député employeur";
        var designation = $"toLower(normalize(trim({expression})))";
        return $$"""
            replace(CASE WHEN {{designation}} ENDS WITH '{{suffix}}'
                THEN left({{designation}}, size({{designation}}) - size('{{suffix}}'))
                ELSE {{designation}} END, '-', ' ')
            """;
    }

    private static string CurrentParliamentaryMandateDocuments => $$"""
        MATCH (state:SourceState)
        WHERE state.id IN ['assemblee', '{{AssembleeConnector.ArchiveSource}}', 'senat']
            AND NOT coalesce(state.internalOnly, false)
        MATCH (export:SourceDocument {id: state.currentDocumentId, connector: state.id, imported: true})
        WHERE export.url = CASE state.id
                WHEN 'assemblee' THEN '{{AssembleeConnector.ExportUrl}}'
                WHEN '{{AssembleeConnector.ArchiveSource}}' THEN '{{AssembleeConnector.ArchiveUrl}}'
                WHEN 'senat' THEN '{{SenatConnector.ExportUrl}}' END
            AND NOT coalesce(export.internalOnly, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: export.id}) }
        """;

    // The career already restricts person and document to current, corroborated identities.
    // Every ordered choice of declared dates must overlap the mandate. Ordering clips the
    // latest feasible start and earliest feasible end when both dates are in the same period.
    private static string VerifiedParliamentaryEmployer => $$"""
        CALL (complete, person, position, document, proof, organization, record, declaration) {
            WITH * WHERE complete AND position.kind = 'professional'
                AND {{HatvpParliamentaryEmploymentTitle("position.title")}}
                AND person.id STARTS WITH 'hatvp:person:' AND declaration.id STARTS WITH 'hatvp:declaration:'
                AND record.type = 'Organisme déclaré' AND organization.id STARTS WITH 'hatvp:org:'
                AND position.startPrecision = {{EmploymentDatePrecision("position.startDate")}}
                AND position.endPrecision = {{EmploymentDatePrecision("position.endDate")}}
            MATCH (hatvp:SourceState {id: 'hatvp', currentDocumentId: document.id})
            WHERE NOT coalesce(hatvp.internalOnly, false)
                AND NOT coalesce(document.internalOnly, false)
                AND none(id IN [document.id, record.id, '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND EXISTS {
                    MATCH (declaration)-[filing:SUPPORTED_BY]->(document)
                    WHERE proof.locator STARTS WITH filing.locator + '/activProfCinqDerniereDto/items['
                }
                AND EXISTS {
                    MATCH (record)-[recordProof:SUPPORTED_BY {positionId: position.id}]->(document)
                    WHERE recordProof.nature = 'declaration' AND recordProof.locator = proof.locator
                        AND recordProof.externalId = declaration.externalId AND recordProof.version = declaration.version
                }
                AND NOT EXISTS {
                    MATCH (position)-[:AT]->(other:Organization)-[:DESCRIBED_BY]->(otherRecord:OrganizationRecord {documentId: document.id})
                    WHERE other <> organization OR otherRecord <> record
                }
            CALL (organization) {
                RETURN EXISTS { {{CurrentOrganizationIdentifierRecords}} } AS hasLegalIdentifier
            }
            WITH {{DeclaredParliamentaryEmployerNameKey("record.name")}} AS employerName,
                left(position.startDate, 10) AS startDate, left(position.endDate, 10) AS endDate
            WHERE NOT hasLegalIdentifier AND employerName <> {{ParliamentaryPersonNameKey("person.name")}}
            WITH employerName, toString({{EarliestPossibleDay("startDate")}}) AS earliestStart,
                toString({{LatestPossibleDay("startDate")}}) AS latestStart,
                toString({{EarliestPossibleDay("endDate")}}) AS earliestEnd,
                toString({{LatestPossibleDay("endDate")}}) AS latestEnd
            WHERE earliestStart <= latestEnd
            WITH employerName, earliestStart, latestEnd,
                CASE WHEN latestStart <= latestEnd THEN latestStart ELSE latestEnd END AS latestFeasibleStart,
                CASE WHEN earliestEnd >= earliestStart THEN earliestEnd ELSE earliestStart END AS earliestFeasibleEnd

            {{CurrentParliamentaryMandateDocuments}}
            WITH *, CASE WHEN export.connector = '{{AssembleeConnector.ArchiveSource}}' THEN 'assemblee' ELSE export.connector END AS authority
            MATCH (parliamentarian:Person)-[identity:SUPPORTED_BY]->(export)
            WHERE parliamentarian.id = authority + ':person:' + parliamentarian.externalId
                AND {{ParliamentaryPersonNameKey("identity.name")}} = employerName
                AND CASE authority WHEN 'assemblee' THEN parliamentarian.externalId =~ 'PA[0-9]+'
                    AND identity.locator = 'json/acteur/' + parliamentarian.externalId + '.json#$.acteur.etatCivil.ident'
                ELSE parliamentarian.externalId =~ '[A-Za-z0-9]{6}' AND identity.locator STARTS WITH 'export_sens.sql#L'
                    AND identity.locator ENDS WITH ' (sen:' + parliamentarian.externalId + ')' END
            WITH parliamentarian, identity, export, authority, earliestStart, latestEnd, latestFeasibleStart, earliestFeasibleEnd,
                left(export.collectedAt, 10) AS observedDay
            WHERE earliestStart <= observedDay
            MATCH (parliamentarian)-[:HELD]->(mandate:Position:Mandate)-[mandateProof:SUPPORTED_BY]->(export)
            MATCH (mandate)-[mandateRelation:AT]->(chamber:Organization)-[:DESCRIBED_BY]->(chamberRecord:OrganizationRecord
                {documentId: export.id})-[chamberProof:SUPPORTED_BY]->(export)
            WHERE mandate.status = 'parliamentary-mandate'
                AND chamber.id = authority + ':org:' + chamberRecord.externalId
                AND mandate.id = authority + ':position:' + mandate.externalId + ':' + chamberRecord.externalId + ':' + parliamentarian.externalId
                AND chamberProof.nature = 'parliamentary-record'
                AND mandateProof.nature = 'parliamentary-record' AND mandateProof.externalId = mandate.externalId
                AND CASE authority WHEN 'assemblee' THEN chamberRecord.type = 'ASSEMBLEE'
                    AND chamberRecord.externalId =~ 'PO[0-9]+' AND mandate.externalId =~ 'PM[0-9]+'
                    AND chamberProof.locator = 'json/organe/' + chamberRecord.externalId + '.json#$.organe'
                    AND mandateProof.locator STARTS WITH 'json/acteur/' + parliamentarian.externalId + '.json#$.acteur.mandats.mandat'
                ELSE chamberRecord.type = 'SENAT' AND chamberRecord.externalId = 'senat' AND mandate.externalId =~ 'elusen:[0-9]+'
                    AND chamberProof.locator = 'export_sens.sql#elusen'
                    AND mandateProof.locator STARTS WITH 'export_sens.sql#L'
                    AND mandateProof.locator ENDS WITH ' (' + mandate.externalId + ')' END
                AND mandateProof.startDate <= observedDay AND mandateProof.startDate <= latestEnd
                AND (mandateProof.endDate IS NULL OR (mandateProof.endDate >= earliestStart
                    AND mandateProof.endDate >= mandateProof.startDate))
                AND (export.connector <> '{{AssembleeConnector.ArchiveSource}}' OR mandateProof.endDate <= observedDay)
                AND NOT coalesce(mandate.dateConflict, false) AND NOT coalesce(mandateProof.dateConflict, false)
            WITH parliamentarian, identity.name AS name, export, mandateProof, authority = 'assemblee'
                AND mandateProof.startDate <= earliestFeasibleEnd AND latestFeasibleStart <= observedDay
                AND (mandateProof.endDate IS NULL OR mandateProof.endDate >= latestFeasibleStart)
                AND {{PositionVisibility("parliamentarian", "mandate", "mandateRelation", "chamber", "export")}}
                AND none(id IN [parliamentarian.legacyId, parliamentarian.previousId, chamberRecord.id,
                    'canonical:person:' + parliamentarian.id, authority + ':position:' + mandate.externalId + ':' + chamberRecord.externalId]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) }) AS verified
            ORDER BY parliamentarian.id, export.connector = 'assemblee' DESC, mandateProof.locator, name
            WITH parliamentarian, head(collect(CASE WHEN verified THEN name END)) AS name,
                collect(DISTINCT CASE WHEN verified THEN export {.*, externalId: mandateProof.externalId,
                locator: mandateProof.locator, nature: mandateProof.nature,
                publishedAt: coalesce(mandateProof.publishedAt, export.publishedAt)} END) AS sources
            LIMIT 2
            WITH collect({employer: parliamentarian { .id, name: name, kind: 'person' }, sources: sources}) AS candidates
            RETURN CASE WHEN size(candidates) = 1 AND size(head(candidates).sources) > 0 THEN head(candidates) END AS verifiedEmployer
        }
        """;
}
