namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public Task<Dictionary<string, object?>[]> CareerAsync(string id, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            MATCH (person:Person {id: $id})-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
            MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
            WHERE {{VisiblePosition}}
            RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
                startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
                endDate: coalesce(proof.endDate, position.endDate), .endPrecision, .dateConflict,
                observedAt: document.publishedAt, organization: {{OrganizationEntity}},
                sources: [{{PositionEvidence}}] } AS data
            ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC, data.id
            SKIP $skip LIMIT $limit
            """, new { id, skip, limit }, token);
}
