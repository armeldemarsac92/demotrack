namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private Task<Dictionary<string, object?>[]> SearchCareersAsync(
        string query, string career, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            $$"""
            MATCH (person:Person)-[:HELD]->(privateRole:Position {sector: 'private'})
            USING INDEX privateRole:Position(sector)
            MATCH (privateRole)-[privateProof:SUPPORTED_BY]->(document:SourceDocument)
            MATCH (person)-[:HELD]->(publicRole:Position {sector: 'public'})-[publicProof:SUPPORTED_BY]->(document)
            MATCH (privateRole)-[privateRelation:AT]->(privateOrg:Organization)
            MATCH (publicRole)-[publicRelation:AT]->(publicOrg:Organization)
            MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
            WHERE toLower(nameProof.name) CONTAINS $query
                AND {{PositionOrganization("privateRole", "privateRelation", "privateOrg")}}
                AND {{PositionOrganization("publicRole", "publicRelation", "publicOrg")}}
                AND EXISTS {
                    MATCH (state:SourceState)
                    WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                }
                AND none(id IN [person.id, privateRole.id, publicRole.id, privateOrg.id, publicOrg.id,
                    privateRole.legacyId, publicRole.legacyId]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND NOT EXISTS { MATCH (privateRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                AND NOT EXISTS { MATCH (publicRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                AND NOT coalesce(privateRole.dateConflict, false) AND NOT coalesce(publicRole.dateConflict, false)
            WITH person, nameProof.name AS name, document, publicProof, privateProof, publicRole, privateRole,
                CASE WHEN $career = 'private-to-public' THEN coalesce(privateProof.endDate, privateRole.endDate)
                    ELSE coalesce(publicProof.endDate, publicRole.endDate) END AS earlierEnd,
                CASE WHEN $career = 'private-to-public' THEN coalesce(publicProof.startDate, publicRole.startDate)
                    ELSE coalesce(privateProof.startDate, privateRole.startDate) END AS laterStart
            WHERE $career = 'mixed' OR (
                earlierEnd IS NOT NULL AND laterStart IS NOT NULL AND
                CASE size(earlierEnd)
                    WHEN 4 THEN date(earlierEnd + '-12-31')
                    WHEN 7 THEN date(earlierEnd + '-01') + duration('P1M') - duration('P1D')
                    ELSE date(earlierEnd)
                END <
                CASE size(laterStart)
                    WHEN 4 THEN date(laterStart + '-01-01')
                    WHEN 7 THEN date(laterStart + '-01')
                    ELSE date(laterStart)
                END
            )
            WITH person, name, document, publicProof, privateProof, publicRole, privateRole
            ORDER BY publicRole.id, privateRole.id, document.id
            WITH person, collect({name: name, sources: [
                document {.*, locator: privateProof.locator, nature: privateProof.nature, role: coalesce(privateProof.title, privateRole.title), sector: 'private'},
                document {.*, locator: publicProof.locator, nature: publicProof.nature, role: coalesce(publicProof.title, publicRole.title), sector: 'public'}
            ]})[0] AS hit
            RETURN person { .id, name: hit.name, kind: 'person', sources: hit.sources } AS data
            ORDER BY toLower(data.name), data.id SKIP $skip LIMIT $limit
            """, new { query, career, skip, limit }, token);
}
