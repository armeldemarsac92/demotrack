namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string PersonCareerMatch = """
        MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
        MATCH (position)-[relation:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})

        """;

    private static string PersonCareerEntry(string sources) => $$"""
        RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
            startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
            endDate: coalesce(proof.endDate, position.endDate), .endPrecision, .dateConflict,
            observedAt: document.publishedAt, organization: {{OrganizationEntity}},
            sources: {{sources}} } AS data
        ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC, data.id
        SKIP $skip LIMIT $limit
        """;

    private static string CanonicalCareerMatch => $$"""
        UNWIND members AS observed
        WITH observed.person AS person, observed.document AS document, excludedPositions, corroboratedMandates
        CALL (person) {
            {{PersonCareerMatch}}
            RETURN position, proof, document AS careerDocument, relation, organization, record
        }
        WITH * WHERE careerDocument = document AND NOT position.id IN excludedPositions AND {{VisiblePosition}}
        """;

    private static string CanonicalCareer => $$"""
        {{CanonicalCareerMatch}}
        WITH * WHERE none(mandate IN corroboratedMandates WHERE mandate.declaredId = position.id)
        WITH *, reduce(proofs = [{{PositionEvidence}}], mandate IN [item IN corroboratedMandates WHERE item.observedId = position.id] |
            proofs + [source IN [mandate.declaration, mandate.appointment]
                WHERE none(existing IN proofs WHERE existing.id = source.id AND existing.locator = source.locator)]) AS careerSources
        {{PersonCareerEntry("careerSources")}}
        """;

    public Task<Dictionary<string, object?>[]> CareerAsync(string id, int skip, int limit, CancellationToken token) =>
        id.StartsWith("canonical:person:", StringComparison.Ordinal)
            ? MapsAsync(CanonicalIdentityMatch + CanonicalCareer, new { id, skip, limit }, token)
            : MapsAsync(ActiveSnapshot + PersonCareerMatch + $$"""
                WHERE person.id = $id AND {{VisiblePosition}}
                {{PersonCareerEntry("[" + PositionEvidence + "]")}}
                """, new { id, skip, limit }, token);
}
