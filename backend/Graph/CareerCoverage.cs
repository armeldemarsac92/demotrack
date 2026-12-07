using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public Task<Dictionary<string, object?>> ReadCareerCoverageAsync(string now, CancellationToken token) =>
        ExecuteInTransactionAsync(async transaction =>
        {
            // Plan each section independently while keeping one read transaction for the report.
            var report = new Dictionary<string, object?> { ["measuredAt"] = now };
            var documentedRoles = (await ReadMetricsAsync(DocumentedEmployerRoleIds))["documentedRoles"];
            var graphReferences = EmployerCandidateReferencesByName(await ReadRowsAsync(EmployerCandidateReferenceGroups));
            await AddMetricsAsync(EmployerCandidateCoverage, new
            {
                documentedRoles,
                graphReferences,
                sources = EmployerCandidateSources,
                maxEmptyAttempts = EmployerCandidateMaxEmptyAttempts
            });
            await AddMetricsAsync(SourceCareerCoverage, new { now, biographySources = BiographySources });
            await AddMetricsAsync(CanonicalCareerCoverage, new { id = (string?)null });
            await AddMetricsAsync(EmployerCoverage);
            await AddMetricsAsync(DocumentCoverage);
            return report;

            async Task AddMetricsAsync(string query, object? parameters = null)
            {
                foreach (var (key, value) in (await ReadMetricsAsync(query, parameters)).Values)
                    report.Add(key, value);
            }

            async Task<IRecord> ReadMetricsAsync(string query, object? parameters = null) =>
                (await ReadRowsAsync(query, parameters)).Single();

            async Task<List<IRecord>> ReadRowsAsync(string query, object? parameters = null)
            {
                token.ThrowIfCancellationRequested();
                var cursor = await transaction.RunAsync(query, parameters ?? new { });
                return await cursor.ToListAsync(token);
            }
        }, static _ => 1, write: false, token);

    private static string SourceCareerCoverage => $$"""
        CALL () {
            {{IdentityCandidatePeople}}
            WITH toLower(trim(person.name)) AS name, count(person) AS mentions
            RETURN sum(mentions) AS sourceIdentities,
                count(CASE WHEN mentions > 1 THEN 1 END) AS sameNameGroups,
                sum(CASE WHEN mentions > 1 THEN mentions ELSE 0 END) AS sameNameMentions
        }
        CALL () {
            {{ActiveSnapshot}}
            {{PersonCareerMatch}}
            WHERE {{VisiblePosition}} AND trim(proof.locator) <> ''
            WITH person, position, state.id AS source, coalesce(proof.sector, position.sector) AS sector,
                CASE WHEN NOT coalesce(proof.dateConflict, false) AND NOT coalesce(position.dateConflict, false)
                    THEN coalesce(proof.endDate, position.endDate) END AS endDate,
                CASE WHEN NOT coalesce(proof.dateConflict, false) AND NOT coalesce(position.dateConflict, false)
                    THEN coalesce(proof.startDate, position.startDate) END AS startDate
            WITH person, count(DISTINCT position) AS positions,
                count(DISTINCT CASE WHEN NOT trim(sector) IN ['', 'unknown'] THEN position END) AS positionsWithSector,
                collect(DISTINCT source) AS sources,
                collect(DISTINCT sector) AS sectors, min({{LatestPossibleDay("endDate")}}) AS firstEnd,
                min(CASE WHEN sector = 'public' THEN {{LatestPossibleDay("endDate")}} END) AS publicEnd,
                min(CASE WHEN sector = 'private' THEN {{LatestPossibleDay("endDate")}} END) AS privateEnd,
                max(CASE WHEN sector = 'public' THEN {{EarliestPossibleDay("startDate")}} END) AS publicStart,
                max(CASE WHEN sector = 'private' THEN {{EarliestPossibleDay("startDate")}} END) AS privateStart
            RETURN count(person) AS sourceCareers,
                count(CASE WHEN positions > 1 THEN 1 END) AS sourceCareersWithSeveralPositions,
                count(CASE WHEN size(sources) > 1 THEN 1 END) AS multisourceSourceCareers,
                sum(positions) AS positions,
                sum(positionsWithSector) AS positionsWithSector,
                count(CASE WHEN 'public' IN sectors AND 'private' IN sectors THEN 1 END) AS sourceMixedCareers,
                count(CASE WHEN publicEnd < privateStart THEN 1 END) AS sourcePublicToPrivateCareers,
                count(CASE WHEN privateEnd < publicStart THEN 1 END) AS sourcePrivateToPublicCareers,
                count(CASE WHEN 'public' IN sectors OR 'dila' IN sources THEN 1 END) AS sourcePublicResponsibilityCareers,
                count(CASE WHEN ('public' IN sectors OR 'dila' IN sources) AND firstEnd < date(left($now, 10))
                    THEN 1 END) AS sourcePublicResponsibilityCareersWithEndedExperience,
                count(CASE WHEN 'dila' IN sources THEN 1 END) AS dilaIdentities,
                count(CASE WHEN any(source IN sources WHERE source IN $biographySources)
                    THEN 1 END) AS biographyIdentities
        }
        CALL () {
            {{ActiveSnapshot}}
            {{PersonCareerMatch}}
            WHERE {{VisiblePosition}}
            RETURN count(DISTINCT CASE WHEN position.dateConflict = true OR proof.dateConflict = true
                THEN position END) AS contradictoryPositions,
                count(DISTINCT CASE WHEN coalesce(trim(proof.locator), '') = '' THEN position END) AS positionsWithoutLocator
        }
        RETURN sourceIdentities, sameNameGroups, sameNameMentions, sourceCareers,
            sourceCareersWithSeveralPositions, sourceMixedCareers, positions, positionsWithSector, multisourceSourceCareers,
            sourcePublicToPrivateCareers, sourcePrivateToPublicCareers, sourcePublicResponsibilityCareers,
            sourcePublicResponsibilityCareersWithEndedExperience, dilaIdentities, biographyIdentities,
            contradictoryPositions, positionsWithoutLocator
        """;

    private static string CanonicalCareerCoverage => $$"""
        CALL () {
            {{CanonicalIdentityMatch}}
            CALL (members, excludedPositions, corroboratedMandates) {
                {{CanonicalCareerMatch()}}
                WITH person, document, position, proof WHERE trim(proof.locator) <> ''
                RETURN count(DISTINCT position) AS positions,
                    collect(DISTINCT coalesce(proof.sector, position.sector)) AS sectors,
                    collect(DISTINCT document.connector) AS sources,
                    collect(DISTINCT CASE WHEN document.connector = 'dila' THEN person.id END) AS dilaIds
            }
            RETURN count(DISTINCT canonical) AS canonicalPeople,
                count(DISTINCT CASE WHEN any(member IN members WHERE member.document.connector <> head(members).document.connector)
                    THEN canonical END) AS multisourcePeople,
                count(DISTINCT CASE WHEN positions > 0 THEN canonical END) AS canonicalCareers,
                count(DISTINCT CASE WHEN positions > 1 THEN canonical END) AS canonicalCareersWithSeveralPositions,
                count(DISTINCT CASE WHEN 'public' IN sectors AND 'private' IN sectors THEN canonical END) AS canonicalMixedCareers,
                count(DISTINCT CASE WHEN size(sources) > 1 THEN canonical END) AS multisourceCanonicalCareers,
                reduce(ids = [], entry IN collect(CASE WHEN size(sources) > 1 THEN dilaIds END) | ids + entry)
                    AS coveredDilaIds
        }
        CALL (coveredDilaIds) {
            {{ActiveSnapshot}}
            {{PersonCareerMatch}}
            WHERE state.id = 'dila' AND {{VisiblePosition}} AND trim(proof.locator) <> ''
            WITH organization.id AS id, record.name AS administration, position.title AS role,
                count(DISTINCT person) AS assignments,
                count(DISTINCT CASE WHEN person.id IN coveredDilaIds THEN person END) AS multisourceAssignments
            ORDER BY id, role
            RETURN collect({organizationId: id, administration: administration, role: role,
                assignments: assignments, multisourceAssignments: multisourceAssignments})
                AS dilaCoverageByAdministrationAndRole
        }
        RETURN canonicalPeople, multisourcePeople, canonicalCareers, canonicalCareersWithSeveralPositions,
            canonicalMixedCareers, multisourceCanonicalCareers, size(coveredDilaIds) AS dilaIdentitiesInMultisourceCareers,
            dilaCoverageByAdministrationAndRole
        """;

    private static string EmployerCoverage => $$"""
        CALL () {
            {{DocumentaryEmployerMatches(uniqueRole: false)}}
            WITH candidateOrganization AS employer, collect(DISTINCT corroboration.siren) AS units,
                collect(DISTINCT CASE WHEN uniqueCorroboration THEN {
                    siren: corroboration.siren, positionId: candidatePosition.id} END) AS roles
            UNWIND units AS documentedSiren
            {{ProjectedDocumentaryEmployer("employer", "documentedSiren")}}
            WITH DISTINCT employer, documentedSiren, units, roles,
                {{RegisteredOrganizationSector("identity.legalForm")}} AS organizationSector
            RETURN collect(CASE WHEN size(units) = 1 THEN employer END) AS documentedEmployers,
                sum(size([role IN roles WHERE role.siren = documentedSiren])) AS documentaryEmployerRoles,
                count(DISTINCT CASE WHEN size(units) = 1 AND organizationSector IS NOT NULL THEN employer END)
                    AS documentaryEmployersWithOrganizationSector
        }
        CALL (documentedEmployers) {
            {{ActiveSnapshot}}
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}} AND NOT coalesce(record.isDirectory, false)
            WITH organization, collect(DISTINCT CASE WHEN {{AttestedOrganizationSiren}} IS NOT NULL AND {{DocumentedSirenProof}}
                THEN {{AttestedOrganizationSiren}} END) AS attestedSirens
            RETURN count(organization) AS organizations,
                count(CASE WHEN organization IN documentedEmployers OR EXISTS {
                    MATCH (organization)-[identity:REGISTERED_AS]->(registry:SourceDocument {imported: true})
                    WHERE identity.siren IN attestedSirens AND {{VisibleLegalDocument("registry")}}
                        AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
                        AND NOT EXISTS {
                            MATCH (legal:LegalIdentityState {siren: identity.siren})
                            WHERE legal.currentDocumentId <> registry.id
                        }
                } THEN 1 END) AS legallyResolvedOrganizations
        }
        CALL () {
            {{ActiveSnapshot}}
            {{PersonCareerMatch}}
            WHERE {{VisiblePosition}} AND trim(proof.locator) <> ''
            WITH DISTINCT organization, record, document, position.id AS positionId,
                state.id AS source, coalesce(proof.sector, position.sector) AS sector
            RETURN count(DISTINCT CASE WHEN sector = 'private' THEN organization END) AS knownPrivateEmployers,
                count(DISTINCT CASE WHEN sector = 'private' AND EXISTS {
                    MATCH (record)-[recordProof:SUPPORTED_BY]->(document)
                    MATCH (organization)-[identity:REGISTERED_AS]->(registry:SourceDocument {imported: true})
                    WHERE identity.siren = {{AttestedOrganizationSiren}} AND {{VisibleLegalDocument("registry")}}
                        AND {{DocumentedSirenProof}}
                        AND (recordProof.attestedSiren IS NULL OR recordProof.positionId = positionId)
                        AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
                        AND NOT EXISTS {
                            MATCH (legal:LegalIdentityState {siren: identity.siren})
                            WHERE legal.currentDocumentId <> registry.id
                        }
                } THEN organization END) AS legallyResolvedPrivateEmployers,
                count(DISTINCT CASE WHEN source = 'hatvp' AND sector IS NULL THEN organization END)
                    AS hatvpOrganizationsUnknownSector
        }
        RETURN organizations, legallyResolvedOrganizations, knownPrivateEmployers, legallyResolvedPrivateEmployers,
            hatvpOrganizationsUnknownSector, size(documentedEmployers) AS documentaryEmployerOrganizations,
            documentaryEmployerRoles, documentaryEmployersWithOrganizationSector
        """;

    private static string EmployerCandidateCoverage => $$"""
        {{EmployerRecordsUsing("$documentedRoles")}}
        WITH DISTINCT key, mention ORDER BY mention
        WITH key, collect(mention) AS inputs
        OPTIONAL MATCH (search:EmployerCandidateSearch {id: key})
        WITH CASE
            WHEN search.checkedAt IS NULL THEN 'pending'
            WHEN search.checkedInputs <> inputs OR
                coalesce(search.checkedGraphOrganizations, []) <> coalesce($graphReferences[key], []) OR
                {{EmployerCandidateAvailabilityChanged("search")}} THEN 'recheck-source-changed'
            WHEN size(coalesce(search.sirens, [])) = 0 AND coalesce(search.emptyAttempts, 1) >= $maxEmptyAttempts
                THEN 'no-match-exhausted'
            WHEN size(coalesce(search.sirens, [])) = 0 THEN 'no-match'
            WHEN size(search.sirens) = 1 THEN 'awaiting-evidence'
            ELSE 'ambiguous' END AS status
        WITH status, count(*) AS names ORDER BY status
        RETURN collect({status: status, names: names}) AS employerCandidates
        """;

    private static string DocumentCoverage => $$"""
        CALL () {
            MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[proof:SUPPORTED_BY]->
                (document:SourceDocument {connector: 'jorf', imported: true})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
            RETURN count(DISTINCT decision) AS jorfMeasures, min(proof.publishedAt) AS firstJorfMeasure,
                max(proof.publishedAt) AS lastJorfMeasure, count(DISTINCT document) AS jorfArchives
        }
        CALL () {
            MATCH (document:SourceDocument {imported: true})
            WHERE document.connector IS NOT NULL AND {{VisibleSourceDocument}} AND (
                document.connector = 'jorf'
                OR EXISTS {
                    MATCH (state:SourceState)
                    WHERE NOT coalesce(state.internalOnly, false) AND (
                        document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                        OR document.id IN state.publicReferenceIds
                    )
                }
                OR EXISTS { MATCH (:LegalIdentityState {currentDocumentId: document.id}) }
            )
            WITH document.connector AS source, count(document) AS documents,
                min(document.publishedAt) AS firstPublication, max(document.publishedAt) AS lastPublication
            ORDER BY source
            RETURN collect({source: source, documents: documents, firstPublication: firstPublication,
                lastPublication: lastPublication}) AS coverageBySource
        }
        CALL () {
            MATCH (state:SourceState)
            WHERE state.id IN ['assemblee-votes', 'senat-votes']
            MATCH (run:ImportRun {source: state.id, status: 'succeeded'})-[:USED]->
                (:SourceDocument {id: state.currentDocumentId})
            WITH state, run ORDER BY run.finishedAt DESC, run.id DESC
            WITH state.id AS source, head(collect(run)) AS run ORDER BY source
            RETURN collect({source: source, received: run.received, resolved: run.valid,
                withoutActor: run.unresolved, withoutBallot: run.positionsWithoutBallot}) AS voteCoverage
        }
        RETURN jorfMeasures, firstJorfMeasure, lastJorfMeasure, jorfArchives, coverageBySource, voteCoverage AS votes,
            COUNT {
                MATCH (position:Position)
                WHERE NOT EXISTS { MATCH (position)-[:SUPPORTED_BY]->(:SourceDocument) }
            } AS storedPositionsWithoutDocument,
            COUNT {
                MATCH (decision:Decision)
                WHERE NOT EXISTS { MATCH (decision)-[:SUPPORTED_BY]->(:SourceDocument) }
            } AS storedDecisionsWithoutDocument
        """;
}
