using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public Task<int> AcceptSenatAgasAsync(string runId, SourceDocument document, SenatAgasSnapshot snapshot,
        bool unchanged, string now, CancellationToken token)
    {
        var source = SenatAgasConnector.Source;
        var actors = $"{SenatConnector.Source}:{snapshot.SenateExportSha256}{SenatImport.MandateDocumentSuffix}";
        var rows = snapshot.Rows.Where(row => row.EmployerCandidate is not null).Select(row =>
        {
            var employer = row.EmployerCandidate!;
            var name = row.CollaboratorDisplayName[(row.CollaboratorDisplayName.IndexOf(' ') + 1)..];
            return new Dictionary<string, object?>
            {
                ["id"] = $"{source}:collaboration:{CollaborationHash(document.Id, row.Locator)}",
                ["withdrawalId"] = $"{source}:collaboration-withdrawal:{CollaborationHash(employer.SenatId, NormalizeCollaboratorName(name.Replace('’', '\'')))}",
                ["senatorId"] = $"{SenatConnector.Source}:person:{employer.SenatId}",
                ["displayName"] = name,
                ["locator"] = row.Locator,
                ["directoryLocator"] = employer.DirectoryLocator,
                ["actorLocator"] = employer.ActorLocator,
                ["mandateLocators"] = employer.MandateLocators
            };
        }).ToArray();

        return AcceptSnapshotAsync(source, runId, document, unchanged, now, document.PublishedAt, null,
            new Dictionary<string, object?> { ["received"] = snapshot.Rows.Count, ["rejected"] = 0 },
            token, records: snapshot.Rows.Count, parliamentaryActors: (SenatConnector.Source, actors),
            agas: new Dictionary<string, object?>
            {
                ["rows"] = rows, ["directorySha256"] = snapshot.DirectorySha256,
                ["directoryUrl"] = SenatAgasConnector.DirectoryUrl,
                ["alphabeticalSha256"] = snapshot.AlphabeticalSha256,
                ["alphabeticalUrl"] = SenatAgasConnector.AlphabeticalPdfUrl
            });
    }

    // Keep the lock order shared by publication purge: senat, then senat-agas.
    private const string LockSenatForAgas = """
        CALL () {
            MATCH (reference:SourceState {id: 'senat'})
            SET reference.lockVersion = coalesce(reference.lockVersion, 0) + 1
            RETURN count(*) AS lockedSenate
        }
        """;

    private const string AgasStage = """
        SET state.internalOnly = true, document.internalOnly = true,
            document.directoryUrl = $agas.directoryUrl, document.directorySha256 = $agas.directorySha256,
            document.alphabeticalUrl = $agas.alphabeticalUrl, document.alphabeticalSha256 = $agas.alphabeticalSha256
        MERGE (document)-[:CORROBORATED_BY]->(actors)
        WITH run, document, actors
        CALL (document, actors) {
            WITH document, actors WHERE NOT $unchanged
            UNWIND $agas.rows AS row
            MATCH (senator:Person {id: row.senatorId})-[:SUPPORTED_BY {locator: row.actorLocator}]->(actors)
            MATCH (senator)-[:HELD]->(mandate:Mandate)-[:AT]->(chamber:Organization {id: 'senat:org:senat'})
            MATCH (mandate)-[proof:SUPPORTED_BY]->(actors)
            WHERE proof.locator IN row.mandateLocators AND proof.startDate <= document.publishedAt
                AND proof.sourceStatus = 'ACTIF' AND (proof.endDate IS NULL OR proof.endDate >= document.publishedAt)
            WITH document, row, senator, chamber, collect({mandate: mandate, locator: proof.locator}) AS mandates
            WHERE size(mandates) = 1
            WITH document, row, senator, chamber, head(mandates).mandate AS mandate, head(mandates).locator AS mandateLocator
            OPTIONAL MATCH (guard:ParliamentaryCollaborationGuard {id: senator.id})
            WITH document, row, senator, chamber, mandate, mandateLocator, guard
            WHERE none(id IN [senator.id, mandate.id, coalesce(mandate.legacyId, mandate.id), chamber.id,
                row.id, row.withdrawalId, document.id, $actorDocumentId] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND (guard IS NULL OR row.withdrawalId IN guard.approvedKeys)
            MERGE (observation:ParliamentaryCollaboration {id: row.id})
            SET observation.kind = 'agas-employer-candidate', observation.displayName = row.displayName,
                observation.observedAt = document.publishedAt, observation.withdrawalId = row.withdrawalId
            MERGE (senator)-[:HAS_COLLABORATION]->(observation)
            MERGE (observation)-[:DURING_MANDATE]->(mandate)
            MERGE (observation)-[evidence:SUPPORTED_BY]->(document)
            SET evidence.locator = row.locator, evidence.directoryLocator = row.directoryLocator,
                evidence.actorLocator = row.actorLocator, evidence.mandateLocator = mandateLocator
        }
        CALL (document) {
            MATCH (observation:ParliamentaryCollaboration)-[:SUPPORTED_BY]->(document)
            WHERE observation.displayName IS NOT NULL
            RETURN count(observation) AS valid
        }
        SET run.valid = valid, run.unresolved = run.received - valid
        """;

    private const string AgasAwaitingReference = """
        WHEN document.alphabeticalSha256 IS NULL OR NOT EXISTS {
            MATCH (reference:SourceState {id: 'senat'})
            MATCH (document)-[:CORROBORATED_BY]->(actors:SourceDocument {
                id: reference.currentDocumentId, connector: 'senat', imported: true
            })
            WHERE coalesce(reference.acceptedSequence, 0) = coalesce(reference.projectedSequence, 0)
                AND (reference.acceptedDocumentId IS NULL OR reference.acceptedDocumentId = actors.id)
        } THEN 'awaiting-reference'
        """;

    private const string AgasProject = """
        CALL (document, outcome) {
            WITH document, outcome WHERE outcome IN ['projected', 'rebuilt']
            MATCH (observation:ParliamentaryCollaboration)-[evidence:SUPPORTED_BY]->(edition:SourceDocument {connector: $source})
            WHERE observation.displayName IS NOT NULL
                AND (edition <> document OR NOT EXISTS {
                    MATCH (document)-[:CORROBORATED_BY]->(actors:SourceDocument)
                    MATCH (senator:Person)-[:HAS_COLLABORATION]->(observation)-[:DURING_MANDATE]->(mandate:Mandate)
                    MATCH (senator)-[:HELD]->(mandate)-[:AT]->(chamber:Organization {id: 'senat:org:senat'})
                    MATCH (senator)-[:SUPPORTED_BY {locator: evidence.actorLocator}]->(actors)<-[proof:SUPPORTED_BY]-(mandate)
                    OPTIONAL MATCH (guard:ParliamentaryCollaborationGuard {id: senator.id})
                    WITH senator, mandate, chamber, actors, proof, evidence, guard, observation, document
                    WHERE proof.locator = evidence.mandateLocator AND proof.startDate <= document.publishedAt AND proof.sourceStatus = 'ACTIF'
                        AND (proof.endDate IS NULL OR proof.endDate >= document.publishedAt)
                        AND none(id IN [senator.id, mandate.id, coalesce(mandate.legacyId, mandate.id), chamber.id,
                            observation.id, observation.withdrawalId, document.id, actors.id] WHERE EXISTS {
                            MATCH (:Withdrawal {id: id})
                        }) AND (guard IS NULL OR observation.withdrawalId IN guard.approvedKeys)
                })
            REMOVE observation.displayName
        }
        CALL (document, outcome, run) {
            WITH document, outcome, run WHERE outcome IN ['projected', 'rebuilt']
            SET run.valid = COUNT {
                MATCH (observation:ParliamentaryCollaboration)-[:SUPPORTED_BY]->(document)
                WHERE observation.displayName IS NOT NULL
            }
            SET run.unresolved = run.received - run.valid
        }
        """;
}
