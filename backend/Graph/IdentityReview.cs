namespace Demotrack.Graph;

internal sealed record IdentityCandidateReview(long People, long Names, bool HasMore);

internal sealed partial class GraphStore
{
    public const string IdentityCandidateSchedule = "identity-candidates";
    private const int IdentityCandidateBatchSize = 500;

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

    private static string MergeIdentityCandidateSchedule => $$"""
        MERGE (schedule:SourceSchedule {id: '{{IdentityCandidateSchedule}}'})
        ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
            schedule.nextDueAt = datetime.realtime('+00:00')
        """;

    // Both producers and the review acquire the schedule lock before updating candidate data.
    // Dirty people keep their previous key until the same transaction refreshes both affected groups.
    private static string QueueIdentityCandidatePeople => $$"""
        WITH people WHERE size(people) > 0
        {{MergeIdentityCandidateSchedule}}
        SET schedule.requestedAt = datetime.realtime('+00:00')
        WITH people, schedule.requestedAt AS requestedAt
        FOREACH (person IN people | SET person.identityCandidateDueAt = coalesce(person.identityCandidateDueAt, requestedAt))
        """;

    private static string RestartIdentityCandidateBootstrap => $$"""
        {{MergeIdentityCandidateSchedule}}
        SET schedule.candidateBootstrapComplete = false, schedule.requestedAt = datetime.realtime('+00:00')
        REMOVE schedule.candidateBootstrapAfter
        """;

    // The projection's document variable is already bound to the incoming version.
    private static string QueueIdentityCandidateDocuments => $$"""
        UNWIND documents AS documentId
        WITH DISTINCT documentId
        MATCH (affectedDocument:SourceDocument {id: documentId})
        CALL (affectedDocument) {
            MATCH (person:Person)-[:SUPPORTED_BY]->(affectedDocument)
            RETURN person
            UNION ALL
            MATCH (person:Person)-[:HELD|DECLARED|SUBJECT_OF]->()-[:SUPPORTED_BY]->(affectedDocument)
            RETURN person
        }
        WITH collect(DISTINCT person) AS people
        {{QueueIdentityCandidatePeople}}
        """;

    private static string QueueWithdrawnIdentityCandidates => $$"""
        CALL (targetId) {
            MATCH (person:Person {id: targetId})
            RETURN person
            UNION ALL
            MATCH (group:IdentityCandidateGroup)-[:HAS_CANDIDATE]->(:Person {id: targetId})
            MATCH (group)-[:HAS_CANDIDATE]->(person:Person)
            RETURN person
            UNION ALL
            MATCH (person:Person)-[:HELD]->(position:Position)
            WHERE position.id = targetId OR position.legacyId = targetId OR position.previousId = targetId
            RETURN person
            UNION ALL
            MATCH (person:Person)-[:HELD]->(:Position)-[:AT]->(:Organization {id: targetId})
            RETURN person
            UNION ALL
            MATCH (person:Person)-[:HELD]->(:Position)-[:DECLARED_IN]->(:Declaration {id: targetId})
            RETURN person
            UNION ALL
            MATCH (person:Person)-[:DECLARED|SUBJECT_OF]->(fact)
            WHERE (fact:Declaration OR fact:Decision) AND fact.id = targetId
            RETURN person
            UNION ALL
            MATCH (document:SourceDocument {id: targetId})
            MATCH (person:Person)-[:SUPPORTED_BY]->(document)
            RETURN person
        }
        WITH collect(DISTINCT person) AS people
        {{QueueIdentityCandidatePeople}}
        """;

    private const string ActiveIdentityDocument = """
        document.imported = true AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        AND (document.connector = 'jorf' OR EXISTS {
            MATCH (state:SourceState {id: document.connector})
            WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
        })
        """;

    private static string ActiveIdentityCandidateKey => $$"""
        CALL (person) {
            WITH person
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
            CALL (person) {
                MATCH (person)-[proof:SUPPORTED_BY]->(document:SourceDocument)
                WHERE {{ActiveIdentityDocument}} AND trim(proof.name) <> ''
                RETURN proof.name AS name, 0 AS priority
                UNION ALL
                MATCH (person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document:SourceDocument)
                MATCH (position)-[relation:AT]->(organization:Organization)
                WHERE {{ActiveIdentityDocument}} AND {{VisiblePosition}} AND trim(proof.locator) <> ''
                RETURN coalesce(proof.name, person.name) AS name, 1 AS priority
                UNION ALL
                MATCH (person)-[:DECLARED|SUBJECT_OF]->(fact)-[proof:SUPPORTED_BY]->(document:SourceDocument)
                WHERE (fact:Declaration OR fact:Decision) AND {{ActiveIdentityDocument}}
                    AND NOT EXISTS { MATCH (:Withdrawal {id: fact.id}) } AND trim(proof.locator) <> ''
                RETURN coalesce(proof.name, person.name) AS name, 1 AS priority
            }
            WITH name, priority WHERE trim(name) <> ''
            ORDER BY priority, name
            LIMIT 1
            WITH reduce(normalized = '', character IN split(normalize(toLower(name), NFD), '') |
                normalized + CASE WHEN character =~ '\\p{M}' THEN ''
                    WHEN character =~ '[\\p{L}\\p{N}]' THEN character ELSE ' ' END) AS candidateName
            UNWIND [part IN split(candidateName, ' ') WHERE part <> ''] AS part
            WITH part ORDER BY part
            WITH trim(reduce(name = '', part IN collect(part) | name + ' ' + part)) AS candidateKey
            RETURN max(CASE WHEN candidateKey <> '' THEN candidateKey END) AS candidateKey
        }
        """;

    public async Task<IdentityCandidateReview> RecordIdentityCandidatesAsync(
        string now, CancellationToken token, int maxBatches = 4)
    {
        long people = 0, names = 0;
        var hasMore = true;
        using var activity = Telemetry.Activities.StartActivity("identity.candidates");
        for (var batch = 0; batch < maxBatches && hasMore; batch++)
        {
            var result = await RecordIdentityCandidateBatchAsync(now, token);
            people += result.People;
            names += result.Names;
            hasMore = result.HasMore;
        }
        if (hasMore)
        {
            await ExecuteAsync(
                """
                MATCH (schedule:SourceSchedule {id: $source})
                SET schedule.requestedAt = datetime.realtime('+00:00')
                """, new { source = IdentityCandidateSchedule }, write: true, token);
        }
        activity?.SetTag("identity.candidates.people", people);
        activity?.SetTag("identity.candidates.names", names);
        activity?.SetTag("identity.candidates.has_more", hasMore);
        activity?.SetTag("identity.candidates.batch_limit", maxBatches);
        if (people > 0) Telemetry.IdentityReviews.Add(people, new KeyValuePair<string, object?>("status", "candidate_reviewed"));
        return new IdentityCandidateReview(people, names, hasMore);
    }

    private async Task<IdentityCandidateReview> RecordIdentityCandidateBatchAsync(string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            {{MergeIdentityCandidateSchedule}}
            SET schedule._writeLock = true
            REMOVE schedule._writeLock
            WITH schedule, coalesce(schedule.candidateBootstrapComplete, false) AS bootstrapped
            CALL (schedule, bootstrapped) {
                CALL (schedule, bootstrapped) {
                    WITH schedule, bootstrapped WHERE NOT bootstrapped
                    MATCH (person:Person)
                    USING INDEX person:Person(id)
                    WHERE person.id > coalesce(schedule.candidateBootstrapAfter, '')
                    RETURN person ORDER BY person.id LIMIT $limit
                    UNION ALL
                    WITH bootstrapped WHERE bootstrapped
                    MATCH (person:Person)
                    USING INDEX person:Person(identityCandidateDueAt)
                    WHERE person.identityCandidateDueAt IS NOT NULL
                    RETURN person ORDER BY person.identityCandidateDueAt LIMIT $limit
                }
                RETURN collect(person) AS people, max(person.id) AS lastPersonId
            }
            FOREACH (_ IN CASE WHEN bootstrapped THEN [] ELSE [1] END |
                SET schedule.candidateBootstrapComplete = size(people) < $limit,
                    schedule.candidateBootstrapAfter = CASE WHEN size(people) = $limit THEN lastPersonId END
            )
            WITH people, bootstrapped
            CALL (people) {
                UNWIND people AS person
                WITH person, person.identityCandidateKey AS previousKey
                {{ActiveIdentityCandidateKey}}
                SET person.identityCandidateKey = candidateKey
                REMOVE person.identityCandidateDueAt
                WITH person, previousKey, candidateKey
                OPTIONAL MATCH (person)<-[:HAS_CANDIDATE]-(previous:IdentityCandidateGroup)
                UNWIND [previousKey, candidateKey, previous.searchName] AS key
                RETURN collect(DISTINCT key) AS keys
            }
            CALL (keys) {
                UNWIND keys AS key
                CALL (key) {
                    MATCH (person:Person {identityCandidateKey: key})
                    USING INDEX person:Person(identityCandidateKey)
                    WHERE person.identityCandidateDueAt IS NULL
                        AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                    RETURN collect(person) AS candidates
                }
                OPTIONAL MATCH (old:IdentityCandidateGroup {searchName: key})
                CALL (old, candidates) {
                    MATCH (old)-[candidate:HAS_CANDIDATE]->(person:Person)
                    WHERE NOT person IN candidates
                    DELETE candidate
                }
                FOREACH (_ IN CASE WHEN old IS NOT NULL AND size(candidates) < 2 THEN [1] ELSE [] END |
                    DETACH DELETE old)
                FOREACH (_ IN CASE WHEN size(candidates) >= 2 THEN [1] ELSE [] END |
                    MERGE (review:IdentityCandidateGroup {searchName: key})
                    SET review.lastObservedAt = $now, review.status = 'unresolved'
                    FOREACH (person IN candidates |
                        MERGE (review)-[candidate:HAS_CANDIDATE]->(person)
                        SET candidate.lastObservedAt = $now))
            }
            RETURN size(people) AS people, size(keys) AS names, size(people) = $limit
                OR (NOT bootstrapped AND EXISTS { MATCH (person:Person) WHERE person.identityCandidateDueAt IS NOT NULL })
                AS hasMore
            """, new { now, limit = IdentityCandidateBatchSize }, write: true, token);
        var row = rows.Single();
        return new IdentityCandidateReview((long)row["people"], (long)row["names"], (bool)row["hasMore"]);
    }
}
