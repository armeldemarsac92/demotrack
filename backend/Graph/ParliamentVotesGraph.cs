using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<string?> CurrentParliamentActorsAsync(string actorSource, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $actorSource})
            RETURN state.currentDocumentId AS id
            """, new { actorSource }, write: false, token);
        return rows.SingleOrDefault()?["id"] as string;
    }

    public async Task WriteVotesAsync(string source, string actorSource, string runId,
        SourceDocument document, string actorDocumentId, IReadOnlyList<ParliamentaryBallot> ballots, CancellationToken token)
    {
        await WriteOwnedAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            WITH document, row, $source + ':' + row.externalId AS ballotId
            MERGE (ballot:ParliamentaryVote {id: ballotId + ':' + document.sha256 + ':' + $actorDocumentId})
            SET ballot.number = row.number, ballot.externalId = row.externalId, ballot.title = row.title,
                ballot.date = row.date, ballot.result = row.result, ballot.actorDocumentId = $actorDocumentId
            MERGE (ballot)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locator
            WITH ballot, row
            CALL (ballot, row) {
                UNWIND row.votes AS vote
                MATCH (person:Person {id: $actorSource + ':person:' + vote.actorId})
                    -[:SUPPORTED_BY]->(:SourceDocument {id: $actorDocumentId})
                MERGE (person)-[relation:VOTED_ON]->(ballot)
                SET relation.position = vote.position, relation.mandateId = vote.mandateId,
                    relation.byDelegation = vote.byDelegation, relation.delegatorId = vote.delegatorId,
                    relation.sourceStatus = vote.sourceStatus, relation.positionReasonCode = vote.positionReasonCode,
                    relation.locator = vote.locator
            }
            """,
            new Dictionary<string, object?>
            {
                ["actorSource"] = actorSource,
                ["actorDocumentId"] = actorDocumentId,
                ["rows"] = ballots.Select(ballot => new Dictionary<string, object?>
                {
                    ["externalId"] = ballot.ExternalId, ["number"] = ballot.Number, ["title"] = ballot.Title,
                    ["date"] = DateText(ballot.Date), ["result"] = ballot.Result, ["locator"] = ballot.Locator,
                    ["votes"] = ballot.Votes.Select(vote => new Dictionary<string, object?>
                    {
                        ["actorId"] = vote.ActorId, ["position"] = vote.Position, ["mandateId"] = vote.MandateId,
                        ["byDelegation"] = vote.ByDelegation, ["delegatorId"] = vote.DelegatorId,
                        ["sourceStatus"] = vote.SourceStatus, ["positionReasonCode"] = vote.PositionReasonCode,
                        ["locator"] = vote.Locator
                    }).ToArray()
                }).ToArray()
            }, token, source);
    }

    public async Task<long> CountVotesAsync(string documentId, string actorDocumentId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {id: $documentId})<-[:SUPPORTED_BY]-(ballot:ParliamentaryVote)<-[vote:VOTED_ON]-(:Person)
            WHERE ballot.actorDocumentId = $actorDocumentId
            RETURN count(vote) AS count
            """, new { documentId, actorDocumentId }, write: false, token);
        return (long)rows.Single()["count"];
    }

    public async Task CompleteVotesAsync(string source, string runId, SourceDocument document, string actorDocumentId,
        string? versionUpdatedAt, bool unchanged, string now, long ballots, long received, long valid,
        int positionsWithoutBallot, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId}),
                (actors:SourceDocument {id: $actorDocumentId, imported: true})
            SET state.currentDocumentId = document.id, state.collectionVersion = actors.id,
                state.publishedAt = document.publishedAt, state.exportLastModified = $versionUpdatedAt,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null, state.records = $valid,
                document.imported = true, document.versionUpdatedAt = coalesce($versionUpdatedAt, document.versionUpdatedAt),
                run.finishedAt = $now, run.status = $status, run.publishedAt = document.publishedAt,
                run.received = $received + $positionsWithoutBallot, run.valid = $valid,
                run.rejected = $positionsWithoutBallot, run.positionsWithoutBallot = $positionsWithoutBallot,
                run.duplicates = 0, run.unresolved = $received - $valid, run.ballots = $ballots
            MERGE (run)-[:USED]->(document)
            MERGE (run)-[:USED]->(actors)
            RETURN run.id AS id
            """,
            new
            {
                source, runId, documentId = document.Id, actorDocumentId, versionUpdatedAt, now, ballots, received, valid,
                positionsWithoutBallot,
                status = unchanged ? "unchanged" : "succeeded"
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"La publication de la source {source} a perdu son verrou.");
        }
    }

    public async Task<string?> ResolveVoteWithdrawalIdAsync(string id, CancellationToken token)
    {
        var parts = id.Split(':');
        if (parts.Length < 2 || parts[0] is not (AssembleeVotes.Source or SenatVotes.Source))
        {
            return null;
        }

        var source = parts[0];
        var isAttribution = parts is [_, "attribution", _, _];
        var externalId = isAttribution ? parts[2] : parts[1];
        var ballotId = $"{source}:{externalId}";
        var ballotPrefix = ballotId + ":";
        var actorSource = source == AssembleeVotes.Source ? AssembleeConnector.Source : SenatConnector.Source;
        var personId = isAttribution ? $"{actorSource}:person:{parts[3]}" : null;
        var rows = await ExecuteAsync(isAttribution
            ? """
              MATCH (:Person {id: $personId})-[:VOTED_ON]->(ballot:ParliamentaryVote)
              WHERE ballot.id STARTS WITH $ballotPrefix
              RETURN $id AS id LIMIT 1
              """
            : """
              MATCH (ballot:ParliamentaryVote)
              WHERE ballot.id STARTS WITH $ballotPrefix AND ($id = $ballotId OR ballot.id = $id)
              RETURN $ballotId AS id LIMIT 1
              """, new { id, ballotId, ballotPrefix, personId }, write: false, token);
        return rows.SingleOrDefault()?["id"] as string;
    }

    public Task<Dictionary<string, object?>[]> VotesAsync(string id, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            """
            MATCH (state:SourceState)
            WHERE state.id IN $voteSources
            MATCH (document:SourceDocument {id: state.currentDocumentId})
            MATCH (person:Person {id: $id})-[vote:VOTED_ON]->(ballot:ParliamentaryVote)-[:SUPPORTED_BY]->(document)
            WHERE ballot.actorDocumentId = state.collectionVersion
                OR (ballot.actorDocumentId IS NULL AND state.collectionVersion IS NULL)
            WITH person, vote, ballot, document, state.id + ':' + ballot.externalId AS ballotId,
                state.id + ':attribution:' + ballot.externalId + ':' + person.externalId AS attributionId
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: ballotId}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: attributionId}) }
                AND NOT EXISTS { MATCH (prior:Withdrawal) WHERE prior.id STARTS WITH ballotId + ':' }
            RETURN ballot { id: ballotId, versionId: ballot.id, attributionId: attributionId,
                .externalId, .number, .title, .date, .result, .actorDocumentId,
                position: vote.position, mandateId: vote.mandateId, byDelegation: vote.byDelegation,
                delegatorId: vote.delegatorId, sourceStatus: vote.sourceStatus, positionReasonCode: vote.positionReasonCode,
                sources: [
                    document {.*, externalId: ballot.externalId, locator: vote.locator, nature: 'parliamentary-record',
                        byDelegation: vote.byDelegation, delegatorId: vote.delegatorId, sourceStatus: vote.sourceStatus,
                        positionReasonCode: vote.positionReasonCode}
                ] } AS data
            ORDER BY data.date DESC, data.id SKIP $skip LIMIT $limit
            """, new { id, skip, limit, voteSources = new[] { AssembleeVotes.Source, SenatVotes.Source } }, token);
}
