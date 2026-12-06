namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<Dictionary<string, object?>[]> CareerAsync(string id, int skip, int limit, CancellationToken token)
    {
        if (!id.StartsWith("canonical:person:", StringComparison.Ordinal))
            return await CareerForIdentitiesAsync([id], null, skip, limit, token);

        var identity = await ReadCanonicalIdentityAsync(id, token);
        return identity is null ? [] : await CareerForIdentitiesAsync(ObservedIdentityIds(identity),
            (string)identity["biographyPositionId"]!, skip, limit, token);
    }

    private Task<Dictionary<string, object?>[]> CareerForIdentitiesAsync(string[] ids, string? summaryId,
        int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
            MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
            WHERE person.id IN $ids AND ($summaryId IS NULL OR position.id <> $summaryId) AND {{VisiblePosition}}
            RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
                startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
                endDate: coalesce(proof.endDate, position.endDate), .endPrecision, .dateConflict,
                observedAt: document.publishedAt, organization: {{OrganizationEntity}},
                sources: [{{PositionEvidence}}] } AS data
            ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC, data.id
            SKIP $skip LIMIT $limit
            """, new { ids, summaryId, skip, limit }, token);
}
