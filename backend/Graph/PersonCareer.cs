using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string PersonCareerMatch = $$"""
        MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
        {{PersonPositionOrganizationMatch}}

        """;

    private const string PersonCareerOrder = "ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC, data.id";

    private static string PersonCareerData(string sources, string sector = "position.sector",
        bool resolveEmployer = false, string? occupant = null)
    {
        var observedAt = resolveEmployer
            ? "CASE WHEN employer IS NOT NULL THEN document.collectedAt ELSE document.publishedAt END"
            : "document.publishedAt";

        return $$"""
        WITH position { .id, title: coalesce(proof.title, position.title), .status, sector: {{sector}}, .kind,
            startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
            endDate: coalesce(proof.endDate, position.endDate), .endPrecision,
            dateConflict: coalesce(proof.dateConflict, position.dateConflict),
            observedAt: {{observedAt}}, sources: {{sources}}{{(occupant is null ? "" : ", person: " + occupant)}} } AS role,
            {{OrganizationEntity}} AS organization{{(resolveEmployer ? ", employer" : "")}}
        WITH {{(resolveEmployer ? "CASE WHEN employer IS NOT NULL THEN role {.*, employer: employer, organization: null} ELSE role {.*, organization: organization} END"
            : "role {.*, organization: organization}")}} AS data
        """;
    }

    private static string PersonCareerPage => $$"""
        RETURN data
        {{PersonCareerOrder}}
        SKIP $skip LIMIT $limit
        """;

    private static string CanonicalCareerMatch(string memberList = "members") => $$"""
        UNWIND {{memberList}} AS observed
        WITH observed.person AS person, observed.document AS document, excludedPositions, corroboratedMandates
        MATCH (person)-[:HELD]->(position:Position)
        WHERE NOT position.id IN excludedPositions
        CALL (person, position, document) {
            MATCH (position)-[proof:SUPPORTED_BY]->(document)
            {{PersonPositionOrganizationMatch}}
            WHERE {{VisiblePosition}}
            RETURN proof, organization, record
        }
        """;

    private static string ConsolidatedDeclaredActivities => $$"""
        WITH *, CASE WHEN document.connector = 'hatvp' AND position.kind IN ['professional', 'consulting', 'management']
            THEN [position.title, record.name, position.kind, position.status, coalesce(position.sector, ''),
                position.startDate, position.startPrecision, position.endDate, position.endPrecision,
                [mandate IN corroboratedMandates WHERE mandate.declaredId = position.id | mandate.decisionId]]
            END AS activity
        WITH *, CASE WHEN activity IS NOT NULL THEN COLLECT {
            MATCH (position)-[:DECLARED_IN]->(declaration:Declaration)
            RETURN DISTINCT declaration
        } ELSE [] END AS declarations
        WITH *, CASE WHEN size(declarations) = 1 THEN head(declarations) END AS declaration
        WITH activity, person, position, document, proof, organization, record, careerSources, declaration, sector,
            coalesce(activity IS NOT NULL AND position.status = 'declared' AND proof.nature = 'declaration'
                AND trim(position.title) <> '' AND trim(record.name) <> ''
                AND NOT position.title IN ['Activité professionnelle déclarée', 'Activité de conseil déclarée',
                    'Fonction dirigeante déclarée']
                AND position.startDate IS NOT NULL AND position.startPrecision IS NOT NULL
                AND position.endDate IS NOT NULL AND position.endPrecision IS NOT NULL
                AND (position.startDate <= position.endDate OR position.startDate STARTS WITH position.endDate)
                AND NOT coalesce(position.dateConflict, false) AND NOT coalesce(proof.dateConflict, false)
                AND (proof.startDate IS NULL OR proof.startDate = position.startDate)
                AND (proof.endDate IS NULL OR proof.endDate = position.endDate)
                AND (proof.title IS NULL OR proof.title = position.title)
                AND (proof.sector IS NULL OR proof.sector = position.sector)
                AND declaration.externalId = proof.externalId AND declaration.version = proof.version
                AND trim(declaration.externalId) <> '' AND trim(declaration.version) <> ''
                AND EXISTS {
                    MATCH (person)-[:DECLARED]->(declaration)-[filing:SUPPORTED_BY]->(document)
                    WHERE trim(filing.locator) <> '' AND proof.locator STARTS WITH filing.locator + '/'
                }, false) AS complete
        {{VerifiedParliamentaryEmployer}}
        WITH CASE WHEN activity IS NOT NULL THEN activity + [verifiedEmployer.employer.id] END AS activity,
            person, position, document, proof, organization, record, declaration, sector, complete,
            verifiedEmployer.employer AS employer, careerSources + coalesce(verifiedEmployer.sources, []) AS careerSources
        ORDER BY position.id, document.id, proof.locator, organization.id, record.id
        WITH activity, collect({position: position, document: document, proof: proof,
            organization: organization, record: record, sources: careerSources, complete: complete,
            sector: sector, employer: employer}) AS entries,
            count(DISTINCT person) AS people, count(DISTINCT declaration) AS filings,
            count(DISTINCT [declaration.externalId, declaration.version]) AS filingReferences,
            count(DISTINCT position) AS roles, count(DISTINCT [document.id, proof.locator]) AS localizers
        WITH entries, activity IS NOT NULL AND size(entries) > 1 AND all(entry IN entries WHERE entry.complete)
            AND size(entries) = people AND size(entries) = filings AND size(entries) = filingReferences
            AND size(entries) = roles AND size(entries) = localizers AS repeated
        CALL (entries, repeated) {
            UNWIND CASE WHEN repeated THEN entries ELSE [] END AS entry
            WITH DISTINCT entry.organization AS organization
            CALL (organization) {
                {{CurrentOrganizationIdentifierRecords}}
                RETURN {{AttestedOrganizationSiren}} AS siren, record.siret AS siret
            }
            RETURN count(DISTINCT siren) <= 1 AND count(DISTINCT siret) <= 1 AS consistentEmployer
        }
        WITH entries, head(entries) AS representative, repeated AND consistentEmployer AS consolidate
        UNWIND CASE WHEN consolidate
            THEN [representative {.*, sources: reduce(sources = [], entry IN entries | sources +
                [source IN entry.sources WHERE none(existing IN sources WHERE
                    existing.id = source.id AND existing.locator = source.locator)])}]
            ELSE entries END AS entry
        WITH entry.position AS position, entry.document AS document, entry.proof AS proof,
            entry.organization AS organization, entry.record AS record, entry.sources AS careerSources,
            entry.sector AS sector, entry.employer AS employer
        """;

    private static string CanonicalCareerRoles(string memberList = "members") => $$"""
        {{CanonicalCareerMatch(memberList)}}
        WITH *, [mandate IN corroboratedMandates WHERE none(other IN corroboratedMandates WHERE
            other.observedId = mandate.observedId AND other.decisionId <> mandate.decisionId) | mandate.declaredId]
            AS mergedDeclarationPositions
        WITH * WHERE NOT position.id IN mergedDeclarationPositions
        WITH *, [item IN corroboratedMandates WHERE item.declaredId = position.id OR
            (item.observedId = position.id AND item.declaredId IN mergedDeclarationPositions)] AS verifiedAppointments
        WITH *, CASE WHEN any(item IN verifiedAppointments WHERE item.publicOffice) THEN 'public' ELSE position.sector END AS sector,
            reduce(proofs = [{{PositionEvidence}}], mandate IN verifiedAppointments |
            proofs + [source IN [mandate.declaration, mandate.appointment]
                WHERE none(existing IN proofs WHERE existing.id = source.id AND existing.locator = source.locator)]) AS careerSources
        {{ConsolidatedDeclaredActivities}}
        """;

    private static string CanonicalCareer => $$"""
        WITH excludedPositions, corroboratedMandates, members + COLLECT {
            UNWIND [member IN members WHERE member.document.connector = 'assemblee' | member.person] AS deputy
            {{CurrentParliamentaryMandateDocuments}}
            WITH deputy, export WHERE export.connector = '{{AssembleeConnector.ArchiveSource}}'
            MATCH (deputy)-[:SUPPORTED_BY]->(export)
            RETURN DISTINCT {person: deputy, document: export} AS observation
        } AS careerMembers
        {{CanonicalCareerRoles("careerMembers")}}
        {{PersonCareerData("careerSources", "sector", resolveEmployer: true)}}
        {{PersonCareerPage}}
        """;

    public Task<Dictionary<string, object?>[]> CareerAsync(string id, int skip, int limit, CancellationToken token) =>
        id.StartsWith("canonical:person:", StringComparison.Ordinal)
            ? MapsAsync(CanonicalIdentityMatch + CanonicalCareer, new { id, skip, limit }, token)
            : MapsAsync(PublicActiveSnapshot + PersonCareerMatch + $$"""
                WHERE person.id = $id AND {{VisiblePosition}}
                {{PersonCareerData("[" + PositionEvidence + "]")}}
                {{PersonCareerPage}}
                """, new { id, skip, limit }, token);
}
