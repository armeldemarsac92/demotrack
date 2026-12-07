using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static readonly string[] EmployerCandidateSources = [.. BiographySources, "hatvp"];
    private const int EmployerCandidateMaxBatchSize = 1_000;
    private const int EmployerCandidateRetryDays = 30;
    private const int EmployerCandidateMaxEmptyAttempts = 3;

    private static string AvailableEmployerCandidateSiren(string expression) => $$"""
        NOT EXISTS { MATCH (:Withdrawal {id: {{expression}}}) }
        AND NOT EXISTS { MATCH (:LegalIdentityState {siren: {{expression}}, diffusionRestricted: true}) }
        """;

    private static string LobbyingEmployerCandidateReferences(string? key = null) => $$"""
            MATCH (state:SourceState {id: 'lobbying'})
            MATCH (document:SourceDocument {id: state.currentDocumentId, connector: state.id, imported: true})
                <-[proof:SUPPORTED_BY]-(record:OrganizationRecord)<-[:DESCRIBED_BY]-(organization:Organization)
            WHERE NOT coalesce(state.internalOnly, false) AND NOT coalesce(document.internalOnly, false)
                AND record.documentId = document.id AND record.siren IS NOT NULL AND record.siret IS NULL
                AND toLower(record.identifierType) = 'siren' AND trim(record.name) <> '' AND trim(proof.locator) <> ''
                AND {{VisibleOrganization}}
                AND none(category IN coalesce(record.lobbyingCategories, []) WHERE toLower(normalize(category)) IN
                    ['travailleur indépendant', 'consultant indépendant', 'avocat indépendant'])
                AND none(id IN [record.id, document.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                AND {{AvailableEmployerCandidateSiren("record.siren")}}
                {{(key is null ? "" : "AND toLower(trim(record.name)) = " + key)}}
            WITH DISTINCT toLower(trim(record.name)) AS key, organization.id AS organizationId,
                record.id AS reference, record.siren AS siren
            ORDER BY organizationId, reference
            """;

    private static string EmployerCandidateReferenceGroups => LobbyingEmployerCandidateReferences() + """

        RETURN key, collect(DISTINCT organizationId) AS organizations
        """;

    private static Dictionary<string, object> EmployerCandidateReferencesByName(IEnumerable<IRecord> rows) =>
        rows.ToDictionary(row => row["key"].As<string>(), row => row["organizations"], StringComparer.Ordinal);

    public async Task<Dictionary<string, object>> ReadEmployerCandidateReferencesAsync(CancellationToken token) =>
        EmployerCandidateReferencesByName(await ExecuteAsync(EmployerCandidateReferenceGroups, null, write: false, token));

    private static string DocumentaryBiographyPresidencies => $$"""
        MATCH (biographies:SourceState)
        WHERE biographies.id IN ['biographies', 'ecologie-biographies'] AND NOT coalesce(biographies.internalOnly, false)
        UNWIND biographies.currentDocumentIds AS noticeId
        MATCH (notice:SourceDocument {id: noticeId, imported: true})
            <-[noticeRecordProof:SUPPORTED_BY]-(noticeRecord:OrganizationRecord)<-[:DESCRIBED_BY]-(noticeOrganization:Organization)
        MATCH (noticeRecord)-[datedReference:IDENTIFIER_SUPPORTED_BY {positionId: noticeRecordProof.positionId}]
            ->(datedDocument:SourceDocument)
        WHERE notice.connector = biographies.id AND noticeRecord.documentId = notice.id AND noticeRecord.type = 'Fondation'
            AND noticeRecordProof.attestedSiren IS NOT NULL
            AND noticeRecord.siret IS NULL AND (noticeRecord.siren IS NULL OR noticeRecord.siren = noticeRecordProof.attestedSiren)
            AND datedReference.nature = 'administrative' AND datedReference.observedOrganizationOn IS NOT NULL
            AND trim(datedReference.locator) <> '' AND {{VisibleIdentifierDocument("datedDocument")}}
            AND {{BiographyOrganizationProofVisibility("noticeRecord", "noticeRecordProof", "notice")}}
        MATCH (biographyPerson:Person)-[:HELD]->(biographyPosition:Position {id: noticeRecordProof.positionId, kind: 'management'})
            -[biographyRelation:AT]->(noticeOrganization)
        MATCH (biographyPosition)-[biographyRole:SUPPORTED_BY]->(notice)
        MATCH (biographyPerson)-[biographyNameProof:SUPPORTED_BY]->(notice)
        WITH *, datedReference.observedOrganizationOn AS observedOn,
            biographyRole.startDate AS roleStart, biographyRole.endDate AS roleEnd,
            toLower(trim(biographyRole.title)) AS office
        WHERE {{PositionVisibility("biographyPerson", "biographyPosition", "biographyRelation", "noticeOrganization", "notice")}}
            AND biographyRole.sector = 'private' AND trim(biographyRole.locator) <> ''
            AND office IN ['présidente', 'président'] AND NOT coalesce(biographyPosition.dateConflict, false)
            AND NOT coalesce(biographyRole.dateConflict, false)
            AND roleStart < left(observedOn, size(roleStart)) AND left(observedOn, size(roleEnd)) < roleEnd
            AND trim(biographyNameProof.name) <> ''
            AND NOT EXISTS {
                MATCH (biographyPerson)-[otherNameProof:SUPPORTED_BY]->(notice)
                WHERE toLower(trim(otherNameProof.name)) <> toLower(trim(biographyNameProof.name))
            }
        """;

    private static string DocumentaryHatvpEmployers(bool scoped) => $$"""
        MATCH (hatvp:SourceState {id: 'hatvp'})
        MATCH (candidateOrganization{{(scoped ? "" : ":Organization")}})-[:DESCRIBED_BY]->(candidateRecord:OrganizationRecord)
            -[candidateProof:SUPPORTED_BY]->(candidateDocument:SourceDocument {
                id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
        WHERE NOT coalesce(hatvp.internalOnly, false) AND candidateRecord.documentId = candidateDocument.id
            AND candidateRecord.siret IS NULL AND candidateRecord.siren IS NULL
            AND trim(candidateProof.locator) <> '' AND candidateProof.nature = 'declaration'
            AND NOT EXISTS { MATCH (:Withdrawal {id: candidateRecord.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: candidateDocument.id}) }
        WITH *
        """;

    // Both sources document the same foundation presidency on the date the legal unit was observed.
    private static string DocumentaryBiographyEmployers(bool scoped) => $$"""
        {{(scoped ? DocumentaryHatvpEmployers(true) : DocumentaryBiographyPresidencies)}}
        {{(scoped ? DocumentaryBiographyPresidencies : DocumentaryHatvpEmployers(false))}}
        WITH * WHERE candidateRecord.name IN noticeRecordProof.documentaryDesignations
        MATCH (declarant:Person)-[:HELD]->(candidatePosition:Position {id: candidateProof.positionId, kind: 'management'})
            -[candidateRelation:AT]->(candidateOrganization)
        MATCH (candidatePosition)-[declarationRole:SUPPORTED_BY]->(candidateDocument)
        WHERE {{PositionVisibility("declarant", "candidatePosition", "candidateRelation", "candidateOrganization", "candidateDocument")}}
            AND candidatePosition.status = 'declared' AND candidatePosition.sector IS NULL
            AND NOT coalesce(candidatePosition.dateConflict, false) AND NOT coalesce(declarationRole.dateConflict, false)
            AND candidateProof.externalId = declarationRole.externalId AND candidateProof.version = declarationRole.version
            AND candidateProof.locator = declarationRole.locator
            AND toLower(trim(declarant.name)) = toLower(trim(biographyNameProof.name))
            AND toLower(trim(candidatePosition.title)) = office
            AND candidatePosition.startDate < left(observedOn, size(candidatePosition.startDate))
            AND left(observedOn, size(candidatePosition.endDate)) < candidatePosition.endDate
        RETURN {{(scoped ? "" : "candidateOrganization, ")}}candidateRecord, candidateDocument, candidatePosition, candidateProof,
            {siren: noticeRecordProof.attestedSiren, observedOn: observedOn,
                sources: [notice {.*, locator: biographyRole.locator, nature: biographyRole.nature}]
                    + {{BiographyIdentifierEvidenceFrom("noticeRecord", "noticeRecordProof")}}} AS verified
        """;

    private static string DocumentaryEmployerMatches(bool uniqueRole = true, bool scoped = false) => $$"""
        CALL ({{(scoped ? "candidateOrganization" : "")}}) {
            {{DocumentaryBiographyEmployers(scoped)}}
            UNION ALL
            {{DocumentaryBodaccEmployers(scoped)}}
        }
        WITH candidateOrganization, candidateRecord, candidateDocument, candidatePosition, candidateProof,
            verified.siren AS verifiedSiren, max(verified.observedOn) AS latestObservation,
            reduce(evidence = [], bundle IN collect(DISTINCT verified.sources) | evidence + bundle) AS documentarySources
        WITH candidateOrganization, candidateRecord, candidateDocument, candidatePosition, candidateProof,
            collect({siren: verifiedSiren, observedOn: latestObservation, sources: documentarySources}) AS matches
        {{(uniqueRole ? "WHERE size(matches) = 1" : "")}}
        UNWIND matches AS corroboration
        WITH candidateOrganization, candidateRecord, candidateDocument, candidatePosition, candidateProof, corroboration,
            size(matches) = 1 AS uniqueCorroboration
        """;

    private static string DocumentedEmployerRoleIds => $$"""
        {{DocumentaryEmployerMatches()}}
        RETURN collect(candidatePosition.id) AS documentedRoles
        """;

    private async Task<object> ReadDocumentedEmployerRoleIdsAsync(CancellationToken token) =>
        (await ExecuteAsync(DocumentedEmployerRoleIds, null, write: false, token)).Single()["documentedRoles"];

    private const string EmployerCandidateDeclarant = """
        CASE WHEN document.connector = 'hatvp' AND position.kind = 'professional'
            AND recordProof.nature = 'declaration' AND proof.nature = 'declaration'
            AND proof.locator CONTAINS '/activProfCinqDerniereDto/items[' AND recordProof.locator = proof.locator
            AND NOT coalesce(position.dateConflict, false) AND NOT coalesce(proof.dateConflict, false)
            THEN person.id END AS declarantId,
        """;

    private static string EmployerRecordsUsing(string documentedRoles, bool includeDeclarants = false) => $$"""
        MATCH (state:SourceState)
        WHERE state.id IN $sources
            AND NOT coalesce(state.internalOnly, false)
        UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS activeDocumentId
        MATCH (document:SourceDocument {id: activeDocumentId}),
            (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
        WHERE document.connector = state.id AND record.siren IS NULL
            AND NOT coalesce(document.internalOnly, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
        MATCH (record)-[recordProof:SUPPORTED_BY]->(document)
        MATCH (person:Person)-[:HELD]->(position:Position {id: recordProof.positionId})-[relation:AT]->(organization)
        MATCH (position)-[proof:SUPPORTED_BY]->(document)
        WHERE {{VisiblePosition}} AND (recordProof.attestedSiren IS NULL OR NOT ({{DocumentedSirenProof}}))
            AND NOT position.id IN {{documentedRoles}}
            AND (document.connector <> 'hatvp' AND coalesce(proof.sector, position.sector) = 'private'
                OR document.connector = 'hatvp' AND coalesce(proof.sector, position.sector) IS NULL
                    AND position.kind IN ['professional', 'consulting', 'management'])
        WITH document, organization, record, trim(record.name) AS name,
            {{(includeDeclarants ? EmployerCandidateDeclarant : "")}}
            CASE WHEN document.connector = 'hatvp' THEN position.id ELSE record.id + '|' + position.id END AS mention
        WHERE size(name) >= 3 AND size(name) <= 180
        WITH document, organization, record, toLower(name) AS key, name, mention{{(includeDeclarants ? ", declarantId" : "")}}
        """;

    private static string EmployerCandidateGroups(bool includeDeclarants = false) => $$"""
        {{EmployerRecordsUsing("$documentedRoles", includeDeclarants)}}
        WITH DISTINCT key, name, organization, record, document, mention{{(includeDeclarants ? ", declarantId" : "")}} ORDER BY mention
        WITH key, min(name) AS name, count(DISTINCT organization) AS mentions,
            collect(DISTINCT {record: record, document: document}) AS evidence,
            collect(DISTINCT mention) AS inputs{{(includeDeclarants ? ", collect(DISTINCT declarantId) AS declarants" : "")}}
        OPTIONAL MATCH (candidate:EmployerCandidateSearch {id: key})
        """;

    private static string EmployerCandidateDue => $$"""
        WITH *, coalesce($graphReferences[key], []) AS graphOrganizations, datetime(candidate.checkedAt) AS checkedAt
        WITH *, checkedAt IS NOT NULL AND (coalesce(candidate.checkedInputs <> inputs, false) OR
            coalesce(candidate.checkedGraphOrganizations, []) <> graphOrganizations OR
            {{EmployerCandidateAvailabilityChanged("candidate")}}) AS inputsChanged
        WHERE checkedAt IS NULL OR inputsChanged OR (
            size(coalesce(candidate.sirens, [])) = 0
            AND coalesce(candidate.emptyAttempts, 1) < $maxEmptyAttempts
            AND checkedAt <= datetime($now) - duration({days: $retryDays})
        )
        """;

    private static string EmployerCandidateAvailabilityChanged(string search) => $$"""
        any(siren IN coalesce({{search}}.sirens, []) WHERE NOT ({{AvailableEmployerCandidateSiren("siren")}}))
        OR any(siren IN coalesce({{search}}.providerSirens, []) WHERE NOT siren IN coalesce({{search}}.sirens, [])
            AND {{AvailableEmployerCandidateSiren("siren")}})
        """;

    private static string VerifiedEmployerCandidateFilings => $$"""
        CALL () {
            MATCH (canonical:CanonicalPerson)
            {{HatvpParliamentIdentityMatch}}
            RETURN canonical, declarant
            UNION
            MATCH (canonical:CanonicalPerson)
            {{HatvpGovernmentIdentityMatch}}
            RETURN canonical, declarant
        }
        WITH declarant.id AS declarantId, collect(DISTINCT canonical.id) AS people
        WHERE size(people) = 1
        WITH head(people) AS personId, collect(declarantId) AS filings
        RETURN collect(filings) AS verifiedFilings
        """;

    // Keep source changes and the existing retry order ahead of initial checks.
    private const string EmployerCandidateOrder = """
        ORDER BY coalesce(inputsChanged, false) DESC, checkedAt IS NULL, checkedAt, local DESC, shared DESC, mentions DESC, key
        """;

    public async Task<long> CountDueEmployerNamesAsync(Dictionary<string, object> graphReferences, string now, CancellationToken token)
    {
        var documentedRoles = await ReadDocumentedEmployerRoleIdsAsync(token);
        var rows = await ExecuteAsync(
            $$"""
            {{EmployerCandidateGroups()}}
            {{EmployerCandidateDue}}
            RETURN count(*) AS ready
            """, new
            {
                sources = EmployerCandidateSources,
                maxEmptyAttempts = EmployerCandidateMaxEmptyAttempts,
                retryDays = EmployerCandidateRetryDays,
                graphReferences,
                documentedRoles,
                now
            }, write: false, token);
        return (long)rows[0]["ready"];
    }

    public async Task<(string Key, string Name)[]> EmployerNamesToCheckAsync(
        Dictionary<string, object> graphReferences, int batchSize, string stageId, string now, CancellationToken token)
    {
        // Plan identity verification independently from the candidate write.
        var verifiedFilings = (await ExecuteAsync(VerifiedEmployerCandidateFilings, null, write: false, token))
            .Single()["verifiedFilings"];
        var documentedRoles = await ReadDocumentedEmployerRoleIdsAsync(token);
        var rows = await ExecuteAsync(
            $$"""
            {{EmployerCandidateGroups(includeDeclarants: true)}}
            CALL (candidate, evidence, inputs) {
                WITH candidate, evidence WHERE candidate.checkedAt IS NOT NULL
                FOREACH (_ IN CASE WHEN candidate.checkedInputs IS NULL THEN [1] ELSE [] END |
                    SET candidate.checkedInputs = inputs,
                        candidate.status = CASE size(coalesce(candidate.sirens, []))
                            WHEN 0 THEN 'no-match' WHEN 1 THEN 'awaiting-evidence' ELSE 'ambiguous' END,
                        candidate.statusReason = CASE size(coalesce(candidate.sirens, []))
                            WHEN 0 THEN 'no-diffusible-candidate' WHEN 1 THEN 'missing-documentary-proof'
                            ELSE 'multiple-unproven-candidates' END
                )
                WITH candidate, evidence
                UNWIND evidence AS item
                WITH candidate, item.record AS record, item.document AS evidenceDocument
                WHERE NOT EXISTS { MATCH (record)-[:HAS_IDENTIFIER_CANDIDATES]->(candidate) }
                MERGE (record)-[:HAS_IDENTIFIER_CANDIDATES]->(candidate)
                MERGE (candidate)-[:BASED_ON]->(evidenceDocument)
            }
            {{EmployerCandidateDue}}
            WITH key, name, mentions, evidence, inputs, checkedAt, inputsChanged,
                size(graphOrganizations) > 0 AS local,
                CASE WHEN checkedAt IS NULL AND size(declarants) > 1 THEN
                    size([filings IN $verifiedFilings WHERE any(filing IN filings WHERE filing IN declarants)]) > 1
                ELSE false END AS shared
            {{EmployerCandidateOrder}} LIMIT $limit
            MERGE (search:EmployerCandidateSearch {id: key})
            ON CREATE SET search.status = 'pending'
            SET search.pendingStageId = $stageId, search.pendingInputs = inputs, search.queuedAt = $now
            WITH search, key, name, mentions, evidence, checkedAt, inputsChanged, local, shared
            UNWIND evidence AS item
            WITH search, key, name, mentions, checkedAt, inputsChanged, local, shared,
                item.record AS record, item.document AS document
            MERGE (record)-[:HAS_IDENTIFIER_CANDIDATES]->(search)
            MERGE (search)-[:BASED_ON]->(document)
            WITH DISTINCT key, name, mentions, checkedAt, inputsChanged, local, shared
            RETURN key, name {{EmployerCandidateOrder}}
            """, new
            {
                sources = EmployerCandidateSources,
                maxEmptyAttempts = EmployerCandidateMaxEmptyAttempts,
                retryDays = EmployerCandidateRetryDays,
                limit = Math.Clamp(batchSize, 1, EmployerCandidateMaxBatchSize),
                graphReferences,
                verifiedFilings,
                documentedRoles,
                stageId,
                now
            }, write: true, token);
        return rows.Select(row => ((string)row["key"], (string)row["name"])).ToArray();
    }

    public async Task<(string? Status, bool RequiresRegistry)?> RecordEmployerCandidatesAsync(
        string key, string stageId, string? url, string[] sirens, string now, CancellationToken token)
    {
        // Lock the search before checking whether a new batch superseded it.
        var rows = await ExecuteAsync(
            $$"""
            MATCH (search:EmployerCandidateSearch {id: $key})
            SET search.pendingStageId = search.pendingStageId
            WITH search WHERE search.pendingStageId = $stageId
            CALL (search) {
                {{LobbyingEmployerCandidateReferences("search.id")}}
                RETURN collect(reference) AS references, collect(DISTINCT organizationId) AS graphOrganizations,
                    collect(DISTINCT siren) AS graphSirens
            }
            WITH search, references, graphOrganizations, graphSirens, $url IS NULL AND size(graphSirens) = 0 AS requiresRegistry,
                CASE WHEN $url IS NOT NULL THEN $sirens ELSE coalesce(search.providerSirens, search.sirens, []) END AS providerSirens
            WITH search, references, graphOrganizations, requiresRegistry, providerSirens,
                [siren IN providerSirens + [local IN graphSirens WHERE NOT local IN providerSirens]
                    WHERE {{AvailableEmployerCandidateSiren("siren")}}] AS identifiers
            FOREACH (_ IN CASE WHEN requiresRegistry THEN [] ELSE [1] END |
                SET search.emptyAttempts = CASE
                    WHEN size(identifiers) > 0 THEN 0
                    WHEN search.checkedInputs <> search.pendingInputs THEN 1
                    ELSE coalesce(search.emptyAttempts, CASE WHEN search.checkedAt IS NULL THEN 0 ELSE 1 END) + 1
                END,
                search.checkedAt = $now, search.providerUrl = coalesce($url, search.providerUrl),
                search.providerSirens = providerSirens, search.sirens = identifiers,
                search.checkedInputs = search.pendingInputs, search.checkedGraphReferences = references,
                search.checkedGraphOrganizations = graphOrganizations,
                search.status = CASE size(identifiers)
                    WHEN 0 THEN 'no-match' WHEN 1 THEN 'awaiting-evidence' ELSE 'ambiguous' END,
                search.statusReason = CASE size(identifiers)
                    WHEN 0 THEN 'no-diffusible-candidate' WHEN 1 THEN 'missing-documentary-proof'
                    ELSE 'multiple-unproven-candidates' END
                REMOVE search.pendingStageId, search.pendingInputs
            )
            RETURN CASE WHEN NOT requiresRegistry THEN search.status END AS status, requiresRegistry
            """, new { key, stageId, url, sirens, now }, write: true, token);
        return rows.Count == 0 ? null : (rows[0]["status"] as string, rows[0]["requiresRegistry"].As<bool>());
    }
}
