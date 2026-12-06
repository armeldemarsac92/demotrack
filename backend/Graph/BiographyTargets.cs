using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<IReadOnlyList<SenateBiographyActor>> StartSenateBiographyDiscoveryAsync(string runId, string now,
        CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (senate:SourceState {id: 'senat'})
            MATCH (document:SourceDocument {id: senate.currentDocumentId, connector: 'senat', imported: true})
            MATCH (biographies:SourceState {id: 'biographies'})
            SET biographies.lockVersion = coalesce(biographies.lockVersion, 0) + 1
            WITH biographies, document
            WHERE biographies.owner = $runId AND biographies.leaseUntil >= datetime()
                AND (biographies.lastSenateDiscoveryAt IS NULL
                    OR datetime(biographies.lastSenateDiscoveryAt) <= datetime($now) - duration('P1D'))
            MATCH (person:Person)-[attestation:SUPPORTED_BY]->(document)
            WHERE person.id = 'senat:person:' + person.externalId
                AND person.externalId =~ '[0-9]{5}[A-Z]' AND attestation.locator IS NOT NULL AND attestation.name IS NOT NULL
                AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
            OPTIONAL MATCH (person)-[:HAS_CANDIDATE]->(target:BiographyTarget)
            WITH biographies, document, person, attestation, target
            WHERE target.lastAttemptedAt IS NULL OR datetime(target.lastAttemptedAt) <= datetime($now) - duration('P30D')
            SET biographies.lastSenateDiscoveryAt = $now
            RETURN person.externalId AS externalId, attestation.name AS name, document.id AS documentId
            ORDER BY coalesce(target.lastAttemptedAt, ''), externalId
            """, new { runId, now }, write: true, token);
        return rows.Select(row => new SenateBiographyActor((string)row["externalId"], (string)row["name"],
            (string)row["documentId"])).ToArray();
    }

    public async Task WriteSenateBiographyTargetAsync(string runId, SenateBiographyResult result, CancellationToken token)
    {
        const string source = BiographyConnector.Source;
        if (result.Document is { } document)
        {
            await WriteDocumentAsync(source, runId, document, token);
        }

        await WriteOwnedAsync(runId, result.Document?.Id ?? "",
            """
            MATCH (senate:SourceState {id: 'senat', currentDocumentId: $actorDocumentId})
            MATCH (person:Person {id: $personId})-[attestation:SUPPORTED_BY]->
                (actors:SourceDocument {id: senate.currentDocumentId, connector: 'senat', imported: true})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
            MERGE (target:BiographyTarget {id: $targetId})
            SET target.status = $status, target.lastAttemptedAt = toString(datetime()), target.url = $url,
                target.indexUrl = $indexUrl, target.indexSha256 = $indexSha256, target.profession = $profession
            MERGE (person)-[:HAS_CANDIDATE]->(target)
            WITH actors, target, attestation
            OPTIONAL MATCH (target)-[previous:ATTESTED_BY|SUPPORTED_BY]->()
            DELETE previous
            WITH DISTINCT actors, target, attestation
            MERGE (target)-[actorProof:ATTESTED_BY]->(actors)
            SET actorProof.locator = attestation.locator
            WITH target
            OPTIONAL MATCH (notice:SourceDocument {id: $documentId, connector: $source})
            FOREACH (_ IN CASE WHEN notice IS NULL THEN [] ELSE [1] END |
                MERGE (target)-[proof:SUPPORTED_BY]->(notice)
                SET proof.locator = 'main/dl/Profession')
            """,
            new Dictionary<string, object?>
            {
                ["personId"] = $"senat:person:{result.Actor.ExternalId}",
                ["actorDocumentId"] = result.Actor.DocumentId,
                ["targetId"] = $"senat:biography-target:{result.Actor.ExternalId}",
                ["status"] = result.Status, ["url"] = result.Url.AbsoluteUri,
                ["indexUrl"] = BiographyConnector.SenateIndex.AbsoluteUri,
                ["indexSha256"] = result.IndexSha256, ["profession"] = result.Profession
            }, token, source, allowEmpty: true);
    }
}
