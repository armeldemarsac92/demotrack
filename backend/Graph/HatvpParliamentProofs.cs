using Demotrack.Ingestion;
using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed record HatvpParliamentEvidence(string ActorId, string ActorDocumentId, string ActorLocator,
    string DeclarantId, string DeclarationId, string ExternalId, string Version, string HatvpDocumentId,
    string DeclarationLocator, string IndexDocumentId, string IndexLocator, string XmlDocumentId,
    string ReferenceId, string DossierUrl);

internal sealed record HatvpParliamentProofCheck(string ReferenceId, string ExportId, string CheckId, string ActiveSince,
    HatvpParliamentReference Reference);

internal sealed partial class GraphStore
{
    internal const string HatvpParliamentProofSource = "hatvp-parliament-proofs";
    private const string HatvpParliamentXmlPrefix = "hatvp:parliament-xml:";
    private const string HatvpParliamentTuplePrefix = "hatvp:parliament-tuple:";

    private static string HatvpParliamentaryEmploymentTitle(string expression) =>
        $"toLower(trim({expression})) =~ '(collaborateur|collaboratrice|assistant|assistante) parlementaire( local| locale)?'";

    // The former XML filename was present in the document ID as well as in its properties.
    // Repoint both staged references and published proof links to the content-addressed document.
    private const string NormalizeHatvpParliamentXml = $$"""
        CALL (state) {
            WITH state WHERE NOT coalesce(state.opaqueXmlDocuments, false)
            CALL () {
                MATCH (legacy:SourceDocument {connector: '{{HatvpParliamentProofSource}}'})
                WHERE legacy.id STARTS WITH 'hatvp:parliament-references:'
                    AND NOT legacy.id STARTS WITH 'hatvp:parliament-references:liste.csv:'
                MERGE (xml:SourceDocument {id: '{{HatvpParliamentXmlPrefix}}' + legacy.sha256})
                ON CREATE SET xml.connector = legacy.connector, xml.sha256 = legacy.sha256, xml.collectedAt = legacy.collectedAt,
                    xml.producer = legacy.producer, xml.dataset = legacy.dataset, xml.license = legacy.license
                WITH legacy, xml
                CALL (legacy, xml) {
                    MATCH (reference:HatvpParliamentReference {xmlDocumentId: legacy.id})
                    SET reference.xmlDocumentId = xml.id
                }
                CALL (legacy, xml) {
                    MATCH (consumer)-[:BASED_ON {role: 'xml'}]->(legacy)
                    MERGE (consumer)-[:BASED_ON {role: 'xml'}]->(xml)
                }
                CALL (legacy, xml) {
                    MATCH (old:Withdrawal {id: legacy.id})
                    MERGE (withdrawal:Withdrawal {id: xml.id})
                    ON CREATE SET withdrawal.createdAt = old.createdAt, withdrawal.reason = old.reason, withdrawal.purgedAt = old.purgedAt
                    DELETE old
                }
                DETACH DELETE legacy
            }
            CALL () {
                MATCH (reference:HatvpParliamentReference)
                WHERE reference.xmlFilename IS NOT NULL
                REMOVE reference.xmlFilename
                FOREACH (_ IN CASE WHEN reference.xmlDocumentId IS NULL THEN [1] ELSE [] END |
                    REMOVE reference.dossierUrl)
            }
            CALL () {
                MATCH (reference:HatvpParliamentReference)
                OPTIONAL MATCH (withdrawal:Withdrawal {id: reference.actorId})
                WITH reference, coalesce(reference.purgedAt, withdrawal.purgedAt) AS purgedAt
                WHERE purgedAt IS NOT NULL
                SET reference = {id: reference.id, purgedAt: purgedAt}
                WITH reference
                MATCH (:SourceDocument)-[row:INDEXES_HATVP_DECLARATION]->(reference)
                DELETE row
            }
            SET state.opaqueXmlDocuments = true
        }
        """;

    // Parliamentary identity comes from the current institutional record. The declarant's name
    // is part of the source-scoped ID created by HatvpImport and attested by this exact declaration.
    private const string HatvpParliamentActorMatch = """
        MATCH (actorState:SourceState {id: split(reference.actorId, ':')[0]})
        MATCH (actor:Person {id: reference.actorId})-[actorName:SUPPORTED_BY]->
            (actorDocument:SourceDocument {id: actorState.currentDocumentId, connector: actorState.id, imported: true})
        WHERE actorState.id IN ['assemblee', 'senat']
            AND actor.id = actorState.id + ':person:' + actor.externalId
            AND actorName.name IS NOT NULL AND actorName.locator IS NOT NULL
            AND none(id IN [actor.id, actorDocument.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    // The index identifies the institutional actor and the XML identifies the filing. The bulk export can omit accents.
    internal const string HatvpParliamentEvidenceMatch = $$"""
        MATCH (proofState:SourceState {id: '{{HatvpParliamentProofSource}}'})
        MATCH (index:SourceDocument {id: proofState.currentDocumentId, connector: proofState.id})
            -[row:INDEXES_HATVP_DECLARATION]->(reference:HatvpParliamentReference)
        WHERE reference.purgedAt IS NULL AND reference.provedAt >= reference.activeSince AND reference.validUntil > datetime.realtime()
        WITH proofState, reference, index, row
        MATCH (xml:SourceDocument {id: reference.xmlDocumentId, connector: proofState.id})
        WHERE none(id IN [index.id, reference.id, xml.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            AND NOT EXISTS {
                MATCH (other:HatvpParliamentReference {externalId: reference.externalId, version: reference.version})
                WHERE other.provedAt >= other.activeSince
                    AND (other.actorId <> reference.actorId OR other.dossierUrl <> reference.dossierUrl)
                    AND EXISTS { MATCH (index)-[:INDEXES_HATVP_DECLARATION]->(other) }
            }
        CALL (reference) {
            {{HatvpParliamentActorMatch}}
            RETURN actor, actorDocument, actorName
        }
        CALL (reference, actorName, actor) {
            MATCH (hatvpState:SourceState {id: 'hatvp'})
            MATCH (hatvpDocument:SourceDocument {id: hatvpState.currentDocumentId, connector: 'hatvp', imported: true})
            MATCH (declaration:Declaration {externalId: reference.externalId, version: reference.version})
            MATCH (declarant:Person)-[:DECLARED]->(declaration)-[declarationProof:SUPPORTED_BY]->(hatvpDocument)
            WITH declarant, declaration, hatvpDocument, declarationProof,
                normalize(toLower(trim(actorName.name)), NFD) AS institutionalName,
                normalize(toLower(trim(declarant.name)), NFD) AS filingName
            WHERE declarant.id STARTS WITH 'hatvp:person:' AND declaration.id STARTS WITH 'hatvp:declaration:'
                AND declarationProof.locator IS NOT NULL
                AND filingName <> '' AND (filingName = institutionalName OR size(filingName) = reduce(
                    matched = 0, character IN split(institutionalName, '') |
                    CASE WHEN matched < 0 THEN -1
                        WHEN character = substring(filingName, matched, 1) THEN matched + 1
                        WHEN character =~ '\\p{M}' THEN matched
                        ELSE -1 END))
                AND none(id IN [declaration.id, declarant.id, hatvpDocument.id, 'canonical:person:' + actor.id]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND NOT EXISTS {
                    MATCH (otherDeclaration:Declaration {externalId: reference.externalId, version: reference.version})
                    MATCH (otherDeclarant:Person)-[:DECLARED]->(otherDeclaration)-[:SUPPORTED_BY]->(hatvpDocument)
                    WHERE otherDeclaration <> declaration OR otherDeclarant <> declarant
                }
            RETURN declarant, declaration, hatvpDocument, declarationProof
        }
        WITH reference, index, xml, actor, actorDocument, actorName, declarant, declaration, hatvpDocument, declarationProof, row, {
            actorId: actor.id, actorDocumentId: actorDocument.id, actorLocator: actorName.locator,
            declarantId: declarant.id, declarationId: declaration.id, externalId: declaration.externalId,
            version: declaration.version, hatvpDocumentId: hatvpDocument.id, declarationLocator: declarationProof.locator,
            indexDocumentId: index.id, indexLocator: row.locator, xmlDocumentId: xml.id, referenceId: reference.id,
            dossierUrl: reference.dossierUrl
        } AS evidence
        """;

    public async Task<HatvpParliamentEvidence[]> FindHatvpParliamentEvidenceAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(HatvpParliamentEvidenceMatch + "\nRETURN DISTINCT evidence", null, write: false, token);
        return rows.Select(row =>
        {
            var proof = row["evidence"].As<IDictionary<string, object>>();
            return new HatvpParliamentEvidence(proof["actorId"].As<string>(), proof["actorDocumentId"].As<string>(),
                proof["actorLocator"].As<string>(), proof["declarantId"].As<string>(), proof["declarationId"].As<string>(),
                proof["externalId"].As<string>(), proof["version"].As<string>(), proof["hatvpDocumentId"].As<string>(),
                proof["declarationLocator"].As<string>(), proof["indexDocumentId"].As<string>(), proof["indexLocator"].As<string>(),
                proof["xmlDocumentId"].As<string>(), proof["referenceId"].As<string>(), proof["dossierUrl"].As<string>());
        }).ToArray();
    }

    public async Task<bool> StoreHatvpParliamentIndexAsync(HatvpParliamentReferenceList index, string observedAt,
        CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            MERGE (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1, state.internalOnly = true
            WITH state WHERE (state.indexObservedAt IS NULL OR state.indexObservedAt <= datetime($observedAt))
                AND NOT EXISTS { MATCH (:Withdrawal {id: $id}) }
            {{NormalizeHatvpParliamentXml}}
            MERGE (index:SourceDocument {id: $id})
            ON CREATE SET index += $properties, index.connector = $source
            WITH state, index
            CALL (state, index) {
                WITH state, index WHERE coalesce(state.currentDocumentId, '') <> index.id
                UNWIND $references AS candidate
                WITH state, index, candidate WHERE NOT EXISTS {
                    MATCH (withdrawal:Withdrawal {id: candidate.actorId}) WHERE withdrawal.purgedAt IS NOT NULL
                }
                MERGE (reference:HatvpParliamentReference {id: candidate.id})
                ON CREATE SET reference.actorId = candidate.actorId
                WITH state, index, candidate, reference WHERE reference.purgedAt IS NULL
                SET reference.activeSince = CASE WHEN EXISTS {
                    MATCH (:SourceDocument {id: state.currentDocumentId})-[:INDEXES_HATVP_DECLARATION]->(reference)
                } THEN reference.activeSince ELSE datetime($observedAt) END
                MERGE (index)-[row:INDEXES_HATVP_DECLARATION]->(reference)
                SET row.locator = candidate.locator
            }
            SET state.indexObservedAt = datetime($observedAt), state.currentDocumentId = index.id
            RETURN index.id
            """,
            new
            {
                source = HatvpParliamentProofSource, id = index.Document.Id, observedAt,
                properties = SourceDocumentProperties(index.Document),
                references = index.References.Select(reference => new Dictionary<string, object>
                {
                    ["id"] = reference.Id, ["actorId"] = reference.ActorId, ["locator"] = reference.Locator
                }).ToArray()
            }, write: true, token);
        return rows.Count == 1;
    }

    private static string DueHatvpParliamentProofs => $$"""
            MATCH (:SourceState {id: '{{HatvpParliamentProofSource}}', currentDocumentId: $indexId})
            MATCH (index:SourceDocument {id: $indexId})-[:INDEXES_HATVP_DECLARATION]->(reference:HatvpParliamentReference)
            MATCH (hatvp:SourceState {id: 'hatvp'})
            MATCH (export:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
            WHERE reference.purgedAt IS NULL
                AND none(id IN [index.id, export.id, reference.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            WITH index, reference, export, hatvp, datetime.realtime() AS now,
                reference.nextCheckAt IS NULL OR reference.checkedAt < reference.activeSince AS newlyReady,
                reference.exportMatched AND reference.exportId <> export.id AND reference.status = 'checked' AND NOT EXISTS {
                    MATCH (export)<-[:SUPPORTED_BY]-(:Declaration {externalId: reference.externalId, version: reference.version})
                } AS exportInvalidated
            WHERE newlyReady OR reference.nextCheckAt <= now OR exportInvalidated
            CALL (reference) {
                {{HatvpParliamentActorMatch}}
                RETURN DISTINCT actor
            }
            """;

    public async Task<HatvpParliamentProofCheck[]> PendingHatvpParliamentProofsAsync(HatvpParliamentReferenceList index, int limit,
        CancellationToken token)
    {
        // A declared staffing role only prioritizes unchecked references until an active link proves the role.
        var rows = await ExecuteAsync(
            $$"""
            MATCH (:SourceState {id: '{{HatvpParliamentProofSource}}', currentDocumentId: $indexId})
            MATCH (index:SourceDocument {id: $indexId})
            MATCH (hatvp:SourceState {id: 'hatvp'})
            MATCH (export:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
            WHERE none(id IN [index.id, export.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            CALL (export) {
                MATCH (person:Person)-[:HELD]->(position:Position {kind: 'professional'})
                    -[roleProof:SUPPORTED_BY]->(export)
                MATCH (person)-[:DECLARED]->(declaration:Declaration)<-[:DECLARED_IN]-(position)
                MATCH (declaration)-[declarationProof:SUPPORTED_BY]->(export)
                MATCH (position)-[relation:AT]->(organization:Organization)
                    -[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: export.id})
                WHERE person.id STARTS WITH 'hatvp:person:' AND declaration.id STARTS WITH 'hatvp:declaration:'
                    AND trim(person.name) <> '' AND trim(declarationProof.locator) <> ''
                    AND roleProof.locator STARTS WITH declarationProof.locator + '/activProfCinqDerniereDto/items['
                    AND roleProof.externalId = declaration.externalId AND roleProof.version = declaration.version
                    AND {{HatvpParliamentaryEmploymentTitle("position.title")}}
                    AND {{PositionVisibility("person", "position", "relation", "organization", "export")}}
                    AND none(id IN [record.id, '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version]
                        WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                RETURN collect(DISTINCT toLower(normalize(trim(person.name)))) AS employmentNames,
                    collect(DISTINCT declaration) AS employmentDeclarations
            }
            CALL (employmentNames) {
                MATCH (assembly:SourceState {id: 'assemblee'})
                MATCH (actor:Person)-[actorName:SUPPORTED_BY]->(actorDocument:SourceDocument
                    {id: assembly.currentDocumentId, connector: assembly.id, imported: true})
                WHERE actor.id = 'assemblee:person:' + actor.externalId AND trim(actorName.locator) <> ''
                    AND toLower(normalize(trim(actorName.name))) IN employmentNames
                    AND none(id IN [actor.id, actorDocument.id, 'canonical:person:' + actor.id]
                        WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                    AND EXISTS {
                        MATCH (actor)-[:HELD]->(mandate:Position:Mandate)-[mandateProof:SUPPORTED_BY]->(actorDocument)
                        MATCH (mandate)-[:AT]->(chamber:Organization)-[:DESCRIBED_BY]->(chamberRecord:OrganizationRecord
                            {documentId: actorDocument.id, type: 'ASSEMBLEE'})-[:SUPPORTED_BY]->(actorDocument)
                        WHERE trim(mandateProof.locator) <> ''
                            AND none(id IN [mandate.id, mandate.legacyId, chamber.id, chamberRecord.id]
                                WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                    }
                RETURN collect(DISTINCT actor.id) AS employmentActors
            }
            CALL (employmentActors, employmentDeclarations) {
                UNWIND employmentActors AS candidateId
                MATCH (canonical:CanonicalPerson {id: 'canonical:person:' + candidateId})
                {{HatvpParliamentIdentityMatch}}
                WITH actor, declaration WHERE declaration IN employmentDeclarations
                RETURN collect(DISTINCT actor.id) AS coveredEmploymentActors
            }
            WITH [actorId IN employmentActors WHERE NOT actorId IN coveredEmploymentActors] AS employmentActors
            CALL () {
                {{DueHatvpParliamentProofs}}
                RETURN actor, reference, export
            }
            WITH actor, reference, export, actor.id IN employmentActors AS prioritizeEmployment
            ORDER BY reference.checkedAt IS NOT NULL, reference.checkedAt, reference.id
            WITH actor, collect(reference) AS candidates, export, prioritizeEmployment
            UNWIND range(0, size(candidates) - 1) AS rank
            WITH candidates[rank] AS reference, export, rank, prioritizeEmployment
            WITH reference, export, rank, reference.checkedAt IS NULL AND prioritizeEmployment AS employmentPriority
            RETURN reference.id AS id, export.id AS exportId,
                coalesce(reference.checkId, '') AS checkId, toString(reference.activeSince) AS activeSince
            ORDER BY rank, reference.checkedAt IS NOT NULL, employmentPriority DESC, reference.checkedAt, reference.id
            LIMIT $limit
            """, new { indexId = index.Document.Id, limit }, write: false, token);
        var references = index.References.ToDictionary(reference => reference.Id, StringComparer.Ordinal);
        return rows.Select(row =>
        {
            var id = row["id"].As<string>();
            return new HatvpParliamentProofCheck(id, row["exportId"].As<string>(), row["checkId"].As<string>(),
                row["activeSince"].As<string>(), references[id]);
        }).ToArray();
    }

    public async Task<(long Ready, long OldestSeconds)> HatvpParliamentProofBacklogAsync(string indexId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            DueHatvpParliamentProofs + """

            WITH DISTINCT reference, now, CASE
                WHEN newlyReady THEN coalesce(reference.activeSince, datetime(index.collectedAt))
                WHEN reference.nextCheckAt <= now THEN reference.nextCheckAt END AS individualDueAt,
                CASE WHEN exportInvalidated THEN coalesce(datetime(hatvp.lastSuccessfulAt), datetime(export.collectedAt))
                END AS exportDueAt
            WITH reference, now, CASE WHEN exportDueAt < individualDueAt OR individualDueAt IS NULL
                THEN exportDueAt ELSE individualDueAt END AS dueAt
            RETURN count(reference) AS ready,
                coalesce(max(duration.inSeconds(dueAt, now).seconds), 0) AS oldestSeconds
            """, new { indexId }, write: false, token);
        var row = rows.Single();
        return (row["ready"].As<long>(), Math.Max(0, row["oldestSeconds"].As<long>()));
    }

    public async Task<bool> StoreHatvpParliamentProofAsync(string indexId, HatvpParliamentProofCheck check,
        HatvpParliamentDeclarationProof? proof, string status, TimeSpan delay, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (state:SourceState {id: $source})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.currentDocumentId = $indexId
            MATCH (index:SourceDocument {id: $indexId})-[:INDEXES_HATVP_DECLARATION]->
                (reference:HatvpParliamentReference {id: $referenceId})
            WHERE reference.purgedAt IS NULL AND coalesce(reference.checkId, '') = $expectedCheckId
                AND reference.activeSince = datetime($activeSince)
                AND none(id IN [index.id, reference.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            {{HatvpParliamentActorMatch}}
            WITH DISTINCT index, reference, datetime.realtime() AS checkedAt,
                EXISTS { MATCH (:Withdrawal {id: $tupleWithdrawalId}) } AS withdrawnTuple,
                EXISTS {
                MATCH (export:SourceDocument {id: $exportId, connector: 'hatvp', imported: true})
                    <-[:SUPPORTED_BY]-(:Declaration {externalId: $externalId, version: $version})
            } AS exportMatched
            SET reference.checkId = $checkId, reference.checkedAt = checkedAt, reference.exportId = $exportId,
                reference.status = $status, reference.nextCheckAt = checkedAt + duration({seconds: $delaySeconds})
            FOREACH (_ IN CASE WHEN $status = 'transient' OR withdrawnTuple THEN [] ELSE [1] END |
                SET reference.externalId = coalesce($externalId, reference.externalId),
                    reference.version = coalesce($version, reference.version), reference.xmlDocumentId = $documentId,
                    reference.dossierUrl = CASE WHEN $documentId IS NOT NULL THEN $dossierUrl END,
                    reference.exportMatched = exportMatched,
                    reference.provedAt = CASE WHEN $documentId IS NOT NULL THEN checkedAt END,
                    reference.validUntil = CASE WHEN $documentId IS NOT NULL THEN checkedAt + duration({days: 45}) END
            )
            FOREACH (_ IN CASE WHEN $documentId IS NULL OR withdrawnTuple THEN [] ELSE [1] END |
                MERGE (xml:SourceDocument {id: $documentId})
                ON CREATE SET xml.connector = $source, xml.sha256 = $sha256, xml.collectedAt = $collectedAt,
                    xml.producer = index.producer, xml.dataset = index.dataset, xml.license = index.license
            )
            WITH reference, withdrawnTuple, checkedAt
            CALL (reference, withdrawnTuple, checkedAt) {
                WITH reference, withdrawnTuple, checkedAt WHERE withdrawnTuple
                SET reference = {id: reference.id, purgedAt: toString(checkedAt)}
                WITH reference
                MATCH (:SourceDocument)-[row:INDEXES_HATVP_DECLARATION]->(reference)
                DELETE row
            }
            RETURN reference.id
            """, new
            {
                source = HatvpParliamentProofSource, indexId, referenceId = check.ReferenceId,
                expectedCheckId = check.CheckId, activeSince = check.ActiveSince, checkId = Guid.NewGuid().ToString("D"), exportId = check.ExportId,
                status, delaySeconds = (long)delay.TotalSeconds,
                documentId = proof is null ? null : HatvpParliamentXmlPrefix + proof.Sha256,
                tupleWithdrawalId = proof is null ? null : $"{HatvpParliamentTuplePrefix}{proof.Uuid:D}:{proof.DeclarationVersion}",
                sha256 = proof?.Sha256, collectedAt = proof?.CollectedAt,
                dossierUrl = check.Reference.DossierUrl,
                externalId = proof?.Uuid.ToString("D"), version = proof?.DeclarationVersion
            }, write: true, token);
        return rows.Count == 1;
    }
}
