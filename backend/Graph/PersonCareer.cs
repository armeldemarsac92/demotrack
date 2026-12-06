namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string PersonCareerMatch = """
        MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
        MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})

        """;

    private const string PersonCareerEntry = $$"""
        RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
            startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
            endDate: coalesce(proof.endDate, position.endDate), .endPrecision, .dateConflict,
            observedAt: document.publishedAt, organization: {{OrganizationEntity}},
            sources: [{{PositionEvidence}}] } AS data
        ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC, data.id
        SKIP $skip LIMIT $limit
        """;

    private static string CanonicalCareerMatch => $$"""
        UNWIND [{person: biography, document: notice}, {person: senator, document: export}] AS observed
        WITH observed.person AS person, observed.document AS document, summary
        {{PersonCareerMatch}}
        WHERE position <> summary AND {{VisiblePosition}}
        """;

    private static string CanonicalCareer => CanonicalCareerMatch + "\n" + PersonCareerEntry;

    public Task<Dictionary<string, object?>[]> CareerAsync(string id, int skip, int limit, CancellationToken token) =>
        id.StartsWith("canonical:person:", StringComparison.Ordinal)
            ? MapsAsync(CanonicalIdentityMatch + CanonicalCareer, new { id, skip, limit }, token)
            : MapsAsync(ActiveSnapshot + PersonCareerMatch + $$"""
                WHERE person.id = $id AND {{VisiblePosition}}
                {{PersonCareerEntry}}
                """, new { id, skip, limit }, token);
}
