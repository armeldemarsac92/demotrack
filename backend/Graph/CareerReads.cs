namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private Task<Dictionary<string, object?>[]> SearchCareersAsync(
        string query, string career, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            """
            MATCH (person:Person)-[:HELD]->(privateRole:Position {sector: 'private'})
            USING INDEX privateRole:Position(sector)
            MATCH (privateRole)-[privateProof:SUPPORTED_BY]->(document:SourceDocument)
            MATCH (person)-[:HELD]->(publicRole:Position {sector: 'public'})-[publicProof:SUPPORTED_BY]->(document)
            MATCH (privateRole)-[:AT]->(privateOrg:Organization), (publicRole)-[:AT]->(publicOrg:Organization)
            WHERE toLower(person.searchName) CONTAINS $query
                AND EXISTS {
                    MATCH (state:SourceState)
                    WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                }
                AND none(id IN [person.id, privateRole.id, publicRole.id, privateOrg.id, publicOrg.id]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND NOT EXISTS { MATCH (privateRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                AND NOT EXISTS { MATCH (publicRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                AND NOT coalesce(privateRole.dateConflict, false) AND NOT coalesce(publicRole.dateConflict, false)
            WITH person, document, publicProof, privateProof, publicRole, privateRole,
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
            WITH person, document, publicProof, privateProof, publicRole, privateRole ORDER BY publicRole.id, privateRole.id
            WITH person, collect([
                document {.*, locator: privateProof.locator, nature: privateProof.nature, role: coalesce(privateProof.title, privateRole.title), sector: 'private'},
                document {.*, locator: publicProof.locator, nature: publicProof.nature, role: coalesce(publicProof.title, publicRole.title), sector: 'public'}
            ])[0] AS sources
            RETURN person { .id, .name, kind: 'person', sources: sources } AS data
            ORDER BY toLower(data.name), data.id SKIP $skip LIMIT $limit
            """, new { query, career, skip, limit }, token);
}
