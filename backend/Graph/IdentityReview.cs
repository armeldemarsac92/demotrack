namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string IdentityCandidatePeople => $$"""
        CALL () {
            {{ActiveSnapshot}}
            MATCH (person:Person)-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document)
            OPTIONAL MATCH (position)-[relation:AT]->(organization:Organization)
            WITH *
            WHERE {{VisiblePosition}}
            RETURN DISTINCT person
            UNION
            MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[:SUPPORTED_BY]->(:SourceDocument {imported: true})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
            RETURN DISTINCT person
        }
        """;

    public async Task<(long Groups, long Candidates)> RecordIdentityCandidatesAsync(
        string now, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.resolve");
        var rows = await ExecuteAsync(
            $$"""
            {{IdentityCandidatePeople}}
            WITH person, reduce(name = '', character IN split(normalize(toLower(person.name), NFD), '') |
                name + CASE WHEN character =~ '\\p{M}' THEN ''
                    WHEN character =~ '[\\p{L}\\p{N}]' THEN character ELSE ' ' END) AS candidateName
            UNWIND [part IN split(candidateName, ' ') WHERE part <> ''] AS part
            WITH person, part ORDER BY part
            WITH person, reduce(name = '', part IN collect(part) | name + ' ' + part) AS candidateKey
            WITH trim(candidateKey) AS searchName, collect(DISTINCT person) AS people
            WHERE size(people) > 1
            MERGE (review:IdentityCandidateGroup {searchName: searchName})
            SET review.lastObservedAt = $now, review.status = 'unresolved'
            FOREACH (person IN people |
                MERGE (review)-[candidate:HAS_CANDIDATE]->(person)
                SET candidate.lastObservedAt = $now)
            RETURN count(review) AS groups, coalesce(sum(size(people)), 0) AS candidates
            """, new { now }, write: true, token);
        var row = rows.Single();
        return ((long)row["groups"], (long)row["candidates"]);
    }
}
