namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string SharedEmployerGroupPage => $$"""
        ORDER BY employer.id, role.startDate IS NULL, role.startDate DESC, role.id, role.person.id
        WITH key, head(collect(employer)) AS employer, collect(DISTINCT role) AS positions,
            count(DISTINCT role.person.id) AS personCount
        WITH *, toLower(normalize(employer.name)) AS sortName
        WHERE personCount >= 2 AND ($term = '' OR sortName CONTAINS $term OR employer.siren = $term
            OR (employer.kind = 'person' AND {{ParliamentaryPersonNameKey("employer.name")}} CONTAINS {{ParliamentaryPersonNameKey("$term")}})
            OR any(role IN positions WHERE toLower(normalize(role.person.name)) CONTAINS $term))
        RETURN {id: key, employer: employer, personCount: personCount, positions: positions, sortName: sortName} AS data
        ORDER BY data.sortName, data.id LIMIT $limit
        """;

    public async Task<Dictionary<string, object?>[]> SharedEmployersAsync(
        string query, int skip, int limit, CancellationToken token)
    {
        var term = query.Normalize();
        var groups = await Task.WhenAll(
            ReadSharedParliamentaryEmployersAsync(term, skip + limit, token),
            ReadSharedRegisteredEmployersAsync(term, skip + limit, token));

        var page = groups.SelectMany(group => group)
            .OrderBy(item => (string)item["sortName"]!, StringComparer.Ordinal)
            .ThenBy(item => (string)item["id"]!, StringComparer.Ordinal)
            .Skip(skip).Take(limit).ToArray();
        foreach (var item in page)
            item.Remove("sortName");
        return page;
    }

    // This preliminary list only determines which declarations to verify with the normal employer proof rules.
    private static string PossibleSharedParliamentaryEmployers => $$"""
        CALL () {
            {{CurrentParliamentaryMandateDocuments}}
            MATCH (person:Person)-[identity:SUPPORTED_BY]->(export)
            WHERE trim(identity.name) <> ''
            RETURN collect(DISTINCT {id: person.id, name: {{ParliamentaryPersonNameKey("identity.name")}}}) AS identities
        }
        MATCH (hatvp:SourceState {id: 'hatvp'})
        WHERE NOT coalesce(hatvp.internalOnly, false)
        MATCH (document:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
            <-[:SUPPORTED_BY]-(role:Position {kind: 'professional'})<-[:HELD]-(declarant:Person)
        MATCH (role)-[:AT]->(:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
        WHERE {{HatvpParliamentaryEmploymentTitle("role.title")}}
            AND EXISTS {
                MATCH (declarant)<-[:OBSERVED_IDENTITY]-(:IdentityLink {active: true})
            }
        WITH {{DeclaredParliamentaryEmployerNameKey("record.name")}} AS name, identities, declarant.id AS declarantId
        UNWIND [identity IN identities WHERE identity.name = name | identity.id] AS employerId
        WITH employerId, collect(DISTINCT declarantId) AS declarants
        WHERE size(declarants) >= 2
        UNWIND declarants AS declarantId
        RETURN collect(DISTINCT declarantId) AS candidates
        """;

    private async Task<Dictionary<string, object?>[]> ReadSharedParliamentaryEmployersAsync(
        string term, int limit, CancellationToken token)
    {
        var candidates = (await ExecuteAsync(PossibleSharedParliamentaryEmployers, null, write: false, token))
            .Single()["candidates"] as IList<object>;
        if (candidates is not { Count: > 0 })
            return [];

        return await MapsAsync($$"""
            {{DeclaredCollaborationRows(forDeputy: false, shared: true)}}
            WITH 'person:' + data.employer.id AS key, data.employer AS employer, data AS role
            {{SharedEmployerGroupPage}}
            """, new { term, limit, id = (string?)null, deputyId = (string?)null, query = (string?)null,
                declarants = candidates }, token);
    }

    private const string PossibleSharedRegisteredEmployers = """
        MATCH (record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document:SourceDocument {imported: true})
        WHERE record.documentId = document.id AND recordProof.attestedSiren IS NOT NULL
            AND EXISTS {
                MATCH (state:SourceState {id: document.connector})
                WHERE NOT coalesce(state.internalOnly, false)
                    AND document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
            }
        MATCH (person:Person)-[:HELD]->(:Position {id: recordProof.positionId, kind: 'professional'})
        WITH recordProof.attestedSiren AS siren, count(DISTINCT person) AS possiblePeople
        WHERE possiblePeople >= 2
        RETURN collect(siren) AS candidates
        """;

    private static string SharedRegisteredEmployers => $$"""
        MATCH (provider:SourceState {id: 'entreprises'})
        WHERE NOT coalesce(provider.internalOnly, false)
        UNWIND $sirens AS candidateSiren
        MATCH (legal:LegalIdentityState {siren: candidateSiren})-[:AUTHORIZES_LEGAL_DOCUMENT]->
            (registry:SourceDocument {connector: 'entreprises', imported: true})
        WHERE legal.currentDocumentId = registry.id AND legal.siren = registry.externalId
            AND NOT coalesce(legal.diffusionRestricted, false) AND {{VisibleLegalDocument("registry")}}
            AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: legal.siren}) }
        MATCH (organization:Organization)-[identity:REGISTERED_AS]->(registry)
        WHERE identity.siren = legal.siren AND trim(identity.locator) <> ''
            AND (legal.projectedOrganizations IS NULL OR organization.id IN legal.projectedOrganizations)
        MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document:SourceDocument {imported: true})
        WHERE record.documentId = document.id AND record.siret IS NULL AND NOT coalesce(record.isDirectory, false)
            AND recordProof.attestedSiren = legal.siren AND (record.siren IS NULL OR record.siren = legal.siren)
            AND recordProof.positionId IS NOT NULL AND recordProof.locator IS NOT NULL
            AND {{DocumentedSirenProof}} AND NOT coalesce(document.internalOnly, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
            AND EXISTS {
                MATCH (state:SourceState {id: document.connector})
                WHERE NOT coalesce(state.internalOnly, false)
                    AND document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
            }
        MATCH (person:Person)-[:HELD]->(position:Position {id: recordProof.positionId, kind: 'professional'})
            -[relation:AT]->(organization)
        MATCH (position)-[proof:SUPPORTED_BY]->(document)
        WHERE {{VisiblePosition}} AND trim(proof.locator) <> '' AND proof.locator = recordProof.locator
            AND proof.nature = recordProof.nature AND proof.nature IN ['declaration', 'institutional-biography']
            AND NOT coalesce(position.dateConflict, false) AND NOT coalesce(proof.dateConflict, false)
            AND coalesce(position.status, '') <> 'planned'
            AND (document.connector <> 'hatvp' OR EXISTS {
                MATCH (person)-[:DECLARED]->(filing:Declaration)<-[:DECLARED_IN]-(position)
                MATCH (filing)-[filingProof:SUPPORTED_BY]->(document)
                WHERE proof.locator STARTS WITH filingProof.locator + '/activProfCinqDerniereDto/items['
                    AND proof.externalId = filing.externalId AND proof.version = filing.version
                    AND recordProof.externalId = filing.externalId AND recordProof.version = filing.version
                    AND NOT EXISTS {
                        MATCH (:Withdrawal {id: '{{HatvpParliamentTuplePrefix}}' + filing.externalId + ':' + filing.version})
                    }
            })
        WITH legal.siren AS siren, collect(DISTINCT {person: person, position: position, proof: proof, organization: organization,
            record: record, recordProof: recordProof, document: document, registry: registry, identity: identity}) AS rows,
            count(DISTINCT person) AS possiblePeople
        WHERE possiblePeople >= 2
        UNWIND rows AS row
        WITH siren, row.person AS person, row.position AS position, row.proof AS proof, row.organization AS organization,
            row.record AS record, row.recordProof AS recordProof, row.document AS document, row.registry AS registry,
            row.identity AS identity
        CALL (organization) {
            {{CurrentOrganizationIdentifierRecords}}
            RETURN collect(DISTINCT {{AttestedOrganizationSiren}}) AS sirens, count(record.siret) AS establishments
        }
        WITH * WHERE sirens = [siren] AND establishments = 0
        CALL (person, document) {
            MATCH (target:CanonicalPerson)-[:RESOLVED_FROM]->(:IdentityLink {active: true})-[:OBSERVED_IDENTITY]->(person)
            WITH DISTINCT target
            {{CanonicalIdentityForTargets}}
            WITH canonical, name, members WHERE any(member IN members WHERE member.person = person AND member.document = document)
            WITH collect(DISTINCT canonical {.id, name: name, kind: 'person'}) AS matches
            WHERE size(matches) = 1
            RETURN head(matches) AS official
        }
        WITH 'siren:' + siren AS key,
            organization {.id, kind: 'organization', name: registry.title, siren: siren} AS employer,
            position, document, official, {{OrganizationEntity}} AS roleOrganization, coalesce(proof.title, position.title) AS title,
            coalesce(proof.startDate, position.startDate) AS startDate, coalesce(proof.endDate, position.endDate) AS endDate,
            [{{PositionEvidence}}, registry {.*, locator: identity.locator, nature: 'legal-register'}]
                + {{BiographyIdentifierEvidence}} AS sources
        WITH key, employer, position {.id, .kind, .status, title: title, person: official, organization: roleOrganization,
            startDate: startDate, endDate: endDate,
            startPrecision: {{EmploymentDatePrecision("startDate")}}, endPrecision: {{EmploymentDatePrecision("endDate")}},
            observedAt: document.collectedAt, relationType: 'documented-professional-employment', sources: sources} AS role
        {{SharedEmployerGroupPage}}
        """;

    private async Task<Dictionary<string, object?>[]> ReadSharedRegisteredEmployersAsync(
        string term, int limit, CancellationToken token)
    {
        var candidates = (await ExecuteAsync(PossibleSharedRegisteredEmployers, null, write: false, token))
            .Single()["candidates"] as IList<object>;
        if (candidates is not { Count: > 0 })
            return [];

        return await MapsAsync(SharedRegisteredEmployers, new { sirens = candidates, term, limit, id = (string?)null }, token);
    }
}
