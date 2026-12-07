namespace Demotrack.Graph;

internal sealed record CareerSearchFilters(string? Source, string? Sector, string? RoleKind,
    string? ProofNature, int? FromYear, int? ToYear)
{
    public bool IsEmpty => Source is null && Sector is null && RoleKind is null && ProofNature is null &&
        FromYear is null && ToYear is null;

    public bool IsValid => (Source is null or "dila" or "hatvp" or "assemblee" or "senat" or "biographies")
        && (Sector is null or "public" or "private")
        && (RoleKind is null || RoleKind.Length is >= 1 and <= 60 && RoleKind.All(character => char.IsAsciiLetter(character) || character is '_' or '-'))
        && (ProofNature is null or "declaration" or "observed" or "parliamentary-record" or "institutional-biography")
        && (FromYear is null or >= 1000 and <= 9999) && (ToYear is null or >= 1000 and <= 9999)
        && (FromYear is null || ToYear is null || FromYear <= ToYear);
}

internal sealed partial class GraphStore
{
    private static string EarliestPossibleDay(string value) => $"""
        CASE size({value})
            WHEN 4 THEN date({value} + '-01-01')
            WHEN 7 THEN date({value} + '-01')
            ELSE date({value})
        END
        """;

    private static string LatestPossibleDay(string value) => $"""
        CASE size({value})
            WHEN 4 THEN date({value} + '-12-31')
            WHEN 7 THEN date({value} + '-01') + duration('P1M') - duration('P1D')
            ELSE date({value})
        END
        """;

    private static string CareerRoleKind(string position) => $$"""
        coalesce({{position}}.kind,
            CASE WHEN {{position}}:Mandate OR {{position}}.status = 'parliamentary-mandate' THEN 'mandate' END)
        """;

    private static string CareerOrganizationScope => $$"""
        CALL () {
            MATCH (target:Organization {id: $organizationId})
            {{CareerOrganizationEquivalents}}
            RETURN collect(DISTINCT {organization: organization, siren: legalIdentity.siren,
                documentaryRoles: documentaryRoles}) AS organizations
        }
        """;

    private async Task<Dictionary<string, object?>[]> SearchCareersAsync(
        string query, string career, int skip, int limit, CancellationToken token, string? organizationId,
        CareerSearchFilters? filters)
    {
        using var activity = Telemetry.Activities.StartActivity("career.consolidate");
        activity?.SetTag("career.scope", career);
        return await MapsAsync(
            $$"""
            {{(organizationId is null ? "WITH [] AS organizations" : CareerOrganizationScope)}}
            CALL () {
                CALL () {
                    {{ActiveSnapshot}}
                    RETURN collect(DISTINCT document) AS currentDocuments
                }
                MATCH (person:Person)-[nameProof:SUPPORTED_BY]->(document:SourceDocument)
                USING SCAN person:Person
                WHERE document IN currentDocuments AND toLower(nameProof.name) CONTAINS $query
                WITH DISTINCT person, document, nameProof.name AS name
                MATCH (person)-[:HELD]->(privateRole:Position)
                WITH DISTINCT person, document, name, privateRole
                MATCH (privateRole)-[privateProof:SUPPORTED_BY]->(document)
                WHERE coalesce(privateProof.sector, privateRole.sector) = 'private' AND trim(privateProof.locator) <> ''
                WITH DISTINCT person, document, name, privateRole, privateProof
                MATCH (person)-[:HELD]->(publicRole:Position)-[publicProof:SUPPORTED_BY]->(document)
                WHERE coalesce(publicProof.sector, publicRole.sector) = 'public' AND trim(publicProof.locator) <> ''
                WITH DISTINCT person, document, name, privateRole, privateProof, publicRole, publicProof
                MATCH (privateRole)-[privateRelation:AT]->(privateOrg:Organization)
                MATCH (publicRole)-[publicRelation:AT]->(publicOrg:Organization)
                WHERE {{PositionOrganization("privateRole", "privateRelation", "privateOrg")}}
                    AND {{PositionOrganization("publicRole", "publicRelation", "publicOrg")}}
                    AND none(id IN [person.id, privateRole.id, publicRole.id, privateOrg.id, publicOrg.id,
                        privateRole.legacyId, publicRole.legacyId, privateRole.previousId, publicRole.previousId]
                        WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
                    AND NOT EXISTS { MATCH (privateRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                    AND NOT EXISTS { MATCH (publicRole)-[:DECLARED_IN]->(decl:Declaration) MATCH (:Withdrawal {id: decl.id}) }
                RETURN person.id AS careerId, name, false AS consolidated, [person.id] AS sourceIds,
                    {position: privateRole, proof: privateProof, organization: privateOrg, document: document,
                        kind: {{CareerRoleKind("privateRole")}}} AS privateRole,
                    {position: publicRole, proof: publicProof, organization: publicOrg, document: document,
                        kind: {{CareerRoleKind("publicRole")}}} AS publicRole
                UNION ALL
                MATCH (target:CanonicalPerson)-[:RESOLVED_FROM]->(:IdentityLink {active: true})
                    -[:OBSERVED_IDENTITY]->(candidate:Person)
                WHERE EXISTS {
                    MATCH (candidate)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(:SourceDocument)
                    WHERE coalesce(proof.sector, position.sector) = 'private'
                }
                WITH DISTINCT target
                {{CanonicalIdentityForTargets}}
                WITH canonical, name, members, excludedPositions WHERE toLower(name) CONTAINS $query
                CALL (members, excludedPositions) {
                    UNWIND members AS observed
                    WITH observed.person AS person, observed.document AS document, excludedPositions
                    MATCH (person)-[:HELD]->(position:Position)
                    WHERE NOT position.id IN excludedPositions
                    CALL (person, position, document) {
                        MATCH (position)-[proof:SUPPORTED_BY]->(document)
                        MATCH (position)-[relation:AT]->(organization:Organization)
                        WHERE {{VisiblePosition}} AND EXISTS {
                            MATCH (organization)-[:DESCRIBED_BY]->(:OrganizationRecord {documentId: document.id})
                        }
                        RETURN proof, organization
                    }
                    WITH DISTINCT position, proof, organization, document, coalesce(proof.sector, position.sector) AS sector
                    WHERE sector IN ['public', 'private'] AND trim(proof.locator) <> ''
                    WITH sector, {position: position, proof: proof, organization: organization, document: document,
                        kind: {{CareerRoleKind("position")}}} AS role
                    RETURN collect(CASE WHEN sector = 'private' THEN role END) AS privateRoles,
                        collect(CASE WHEN sector = 'public' THEN role END) AS publicRoles
                }
                UNWIND privateRoles AS privateRole
                UNWIND publicRoles AS publicRole
                RETURN canonical.id AS careerId, name, true AS consolidated,
                    [member IN members | member.person.id] AS sourceIds, privateRole, publicRole
            }
            WITH careerId, name, consolidated, sourceIds, privateRole, publicRole, organizations
            WHERE NOT coalesce(privateRole.position.dateConflict, false) AND NOT coalesce(publicRole.position.dateConflict, false)
                AND NOT coalesce(privateRole.proof.dateConflict, false) AND NOT coalesce(publicRole.proof.dateConflict, false)
                AND any(role IN [privateRole, publicRole] WHERE
                    ($organizationId IS NULL OR any(entry IN organizations WHERE entry.organization = role.organization
                        AND (entry.siren IS NULL OR any(proved IN entry.documentaryRoles WHERE
                            proved.position = role.position AND proved.document = role.document) OR EXISTS {
                            WITH role.organization AS organization, role.document AS document, role.position AS position
                            WHERE {{CareerRoleSiren("entry.siren")}}
                            RETURN 1 AS attested
                        })))
                    AND ($source IS NULL OR role.document.connector = $source
                        OR ($source = 'biographies' AND role.document.connector = 'ecologie-biographies'))
                    AND ($sector IS NULL OR coalesce(role.proof.sector, role.position.sector) = $sector)
                    AND ($roleKind IS NULL OR role.kind = $roleKind)
                    AND ($proofNature IS NULL OR role.proof.nature = $proofNature)
                    AND ($fromYear IS NULL OR toInteger(left(coalesce(role.proof.endDate, role.position.endDate,
                        role.proof.startDate, role.position.startDate), 4)) >= $fromYear)
                    AND ($toYear IS NULL OR toInteger(left(coalesce(role.proof.startDate, role.position.startDate,
                        role.proof.endDate, role.position.endDate), 4)) <= $toYear)
                )
            WITH careerId, name, consolidated, sourceIds, privateRole, publicRole,
                CASE WHEN $career = 'private-to-public' THEN coalesce(privateRole.proof.endDate, privateRole.position.endDate)
                    ELSE coalesce(publicRole.proof.endDate, publicRole.position.endDate) END AS earlierEnd,
                CASE WHEN $career = 'private-to-public' THEN coalesce(publicRole.proof.startDate, publicRole.position.startDate)
                    ELSE coalesce(privateRole.proof.startDate, privateRole.position.startDate) END AS laterStart
            WHERE $career = 'mixed' OR (
                earlierEnd IS NOT NULL AND laterStart IS NOT NULL AND
                {{LatestPossibleDay("earlierEnd")}} < {{EarliestPossibleDay("laterStart")}}
            )
            WITH careerId, name, consolidated, sourceIds, privateRole, publicRole
            ORDER BY publicRole.position.id, privateRole.position.id, publicRole.document.id, privateRole.document.id
            WITH careerId, consolidated, sourceIds, head(collect({name: name, roles: [privateRole, publicRole]})) AS hit
            WITH collect({id: careerId, consolidated: consolidated, sourceIds: sourceIds, name: hit.name, roles: hit.roles}) AS hits
            WITH hits, reduce(ids = [], entry IN [row IN hits WHERE row.consolidated] | ids + entry.sourceIds) AS consolidatedIds
            UNWIND hits AS hit
            WITH hit WHERE hit.consolidated OR NOT hit.id IN consolidatedIds
            ORDER BY toLower(hit.name), hit.id SKIP $skip LIMIT $limit
            UNWIND hit.roles AS role
            WITH hit.id AS careerId, hit.name AS name, role.document AS document, role.position AS position,
                role.proof AS proof, role.organization AS organization, role.kind AS kind
            OPTIONAL MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
            {{CareerRoleLegalIdentity()}}
            WITH careerId, name, coalesce(proof.startDate, position.startDate) AS startDate,
                coalesce(proof.endDate, position.endDate) AS endDate, position, proof, organization, document, record, kind,
                roleLegalIdentity AS legalIdentity
            WITH careerId, name, position { .id, .status, kind: kind, sector: coalesce(proof.sector, position.sector),
                title: coalesce(proof.title, position.title), startDate: startDate, endDate: endDate,
                startPrecision: CASE size(startDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' END,
                endPrecision: CASE size(endDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' END,
                observedAt: document.publishedAt, legalIdentity: legalIdentity,
                organization: organization { .id, name: coalesce(record.name, organization.id),
                    kind: 'organization', subtitle: record.type } } AS role,
                {{PositionEvidence}} AS evidence
            ORDER BY role.sector
            WITH careerId, name, collect(role {.*, sources: [evidence] +
                    [source IN coalesce(role.legalIdentity.sources, []) WHERE source.id <> evidence.id]}) AS positions,
                collect(evidence {.*, role: role.title, sector: role.sector}) AS sources
            RETURN {id: careerId, name: name, kind: 'person', positions: positions, sources: sources} AS data
            ORDER BY toLower(data.name), data.id
            """, new
            {
                query, career, skip, limit, organizationId, id = (string?)null, source = filters?.Source,
                sector = filters?.Sector, roleKind = filters?.RoleKind, proofNature = filters?.ProofNature,
                fromYear = filters?.FromYear, toYear = filters?.ToYear
            }, token);
    }
}
