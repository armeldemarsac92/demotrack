namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string EarliestPossibleDay(string value) => $"""
        CASE size({value})
            WHEN 4 THEN date({value} + '-01-01')
            WHEN 7 THEN date({value} + '-01')
            ELSE date({value})
        END
        """;

    private static string LatestPossibleDay(string value) => $"""
        CASE size({value})
            WHEN 4 THEN date({value} + '-12-31')
            WHEN 7 THEN date({value} + '-01') + duration('P1M') - duration('P1D')
            ELSE date({value})
        END
        """;

    private Task<Dictionary<string, object?>[]> SearchCareersAsync(
        string query, string career, int skip, int limit, CancellationToken token, string? organizationId) =>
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
                AND ($organizationId IS NULL OR $organizationId IN [privateOrg.id, publicOrg.id])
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
            WITH person, nameProof.name AS name, document, publicProof, privateProof, publicRole, privateRole, publicOrg, privateOrg,
                CASE WHEN $career = 'private-to-public' THEN coalesce(privateProof.endDate, privateRole.endDate)
                    ELSE coalesce(publicProof.endDate, publicRole.endDate) END AS earlierEnd,
                CASE WHEN $career = 'private-to-public' THEN coalesce(publicProof.startDate, publicRole.startDate)
                    ELSE coalesce(privateProof.startDate, privateRole.startDate) END AS laterStart
            WHERE $career = 'mixed' OR (
                earlierEnd IS NOT NULL AND laterStart IS NOT NULL AND
                {{LatestPossibleDay("earlierEnd")}} < {{EarliestPossibleDay("laterStart")}}
            )
            WITH person, name, document, publicProof, privateProof, publicRole, privateRole, publicOrg, privateOrg
            ORDER BY publicRole.id, privateRole.id, document.id
            WITH person, head(collect({
                name: name, document: document,
                roles: [
                    {position: privateRole, proof: privateProof, organization: privateOrg},
                    {position: publicRole, proof: publicProof, organization: publicOrg}
                ]
            })) AS hit
            ORDER BY toLower(hit.name), person.id SKIP $skip LIMIT $limit
            UNWIND hit.roles AS role
            WITH person, hit.name AS name, hit.document AS document, role.position AS position,
                role.proof AS proof, role.organization AS organization
            OPTIONAL MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
            WITH person, name, position { .id, .sector, .status, .kind, title: coalesce(proof.title, position.title),
                startDate: coalesce(proof.startDate, position.startDate), endDate: coalesce(proof.endDate, position.endDate),
                observedAt: document.publishedAt,
                organization: CASE WHEN record IS NOT NULL THEN {{OrganizationEntity}} END } AS role,
                {{PositionEvidence}} AS evidence
            ORDER BY role.sector
            WITH person, name, collect(role {.*, sources: [evidence]}) AS positions,
                collect(evidence {.*, role: role.title, sector: role.sector}) AS sources
            RETURN person { .id, name: name, kind: 'person', positions: positions, sources: sources } AS data
            ORDER BY toLower(data.name), data.id
            """, new { query, career, skip, limit, organizationId }, token);
}
