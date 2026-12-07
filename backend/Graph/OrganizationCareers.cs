namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string CurrentOrganizationIdentifierRecords => $$"""
        MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document:SourceDocument)
        WITH DISTINCT organization, record, recordProof, document
        WHERE ({{AttestedOrganizationSiren}} IS NOT NULL OR record.siret IS NOT NULL)
            AND record.documentId = document.id AND {{DocumentedSirenProof}}
            AND EXISTS {
                MATCH (state:SourceState {id: document.connector})
                WHERE NOT coalesce(state.internalOnly, false)
                    AND document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
            }
            AND NOT coalesce(record.isDirectory, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        """;

    private static string CurrentOrganizationSirens => $$"""
        {{CurrentOrganizationIdentifierRecords}}
        RETURN collect(DISTINCT {{AttestedOrganizationSiren}}) AS sirens, collect(DISTINCT record.siret) AS sirets,
            reduce(sources = [], evidence IN collect(DISTINCT CASE WHEN {{AttestedOrganizationSiren}} IS NOT NULL
                AND coalesce(recordProof.locator, record.locator) IS NOT NULL
                THEN [{{OrganizationEvidence}}] + {{BiographyIdentifierEvidence}} END) | sources + evidence) AS sirenEvidence
        """;

    // Check every corroborated SIREN for the organization before selecting its unambiguous roles.
    private static string CareerOrganizationAttestation => $$"""
        CALL (organization) {
            {{CurrentOrganizationSirens}}
        }
        WITH * WHERE size(sirets) = 0 AND (size(sirens) = 0 OR sirens = [siren])
        CALL (organization, siren, registry, legal, identity) {
            WITH *, organization AS candidateOrganization
            WHERE organization.id STARTS WITH 'hatvp:org:'
                AND (legal.projectedOrganizations IS NULL OR organization.id IN legal.projectedOrganizations)
                AND trim(identity.locator) <> ''
            {{DocumentaryEmployerMatches(uniqueRole: false, scoped: true)}}
            WITH candidatePosition, candidateDocument, candidateProof, corroboration, uniqueCorroboration, identity, registry, siren
            ORDER BY candidatePosition.id, candidateDocument.id
            WITH collect(DISTINCT corroboration.siren) AS units,
                collect(CASE WHEN uniqueCorroboration THEN {
                    position: candidatePosition, document: candidateDocument,
                    legalIdentity: {{DocumentaryEmployerIdentity("candidateDocument", "candidateProof", "corroboration")}}
                } END) AS roles
            WHERE size(units) = 0 OR units = [siren]
            RETURN roles
        }
        WITH sirenEvidence, roles
        WHERE size(sirenEvidence) > 0 OR size(roles) > 0
        RETURN {sources: CASE WHEN size(sirenEvidence) > 0 THEN sirenEvidence
            ELSE head(roles).legalIdentity.sources[1..] END,
            roles: roles} AS attestation
        """;

    private static string CareerOrganizationEquivalents => $$"""
        WHERE NOT EXISTS { MATCH (:Withdrawal {id: target.id}) }
        CALL (target) {
            RETURN target AS organization, null AS legalIdentity, [] AS documentaryRoles
            UNION ALL
            MATCH (target)-[registration:REGISTERED_AS]->
                (registry:SourceDocument {connector: 'entreprises', imported: true})
            WHERE registry.externalId = registration.siren
            WITH DISTINCT target, registry, registry.externalId AS siren
            MATCH (legal:LegalIdentityState {siren: siren, currentDocumentId: registry.id})
                -[:AUTHORIZES_LEGAL_DOCUMENT]->(registry)
            WHERE NOT coalesce(legal.diffusionRestricted, false)
                AND {{VisibleLegalDocument("registry")}}
                AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: siren}) }
            MATCH (member:Organization)-[identity:REGISTERED_AS {siren: siren}]->(registry)
            WHERE member = target OR trim(identity.locator) <> ''
            CALL (member, siren, registry, legal, identity) {
                WITH member AS organization, siren, registry, legal, identity
                {{CareerOrganizationAttestation}}
            }
            WITH target, registry, siren, collect({organization: member, attestation: attestation,
                locator: identity.locator}) AS members
            WITH *, head([member IN members WHERE member.organization = target]) AS original
            WHERE original IS NOT NULL
            UNWIND [member IN members WHERE member.organization <> target] AS equivalent
            RETURN DISTINCT equivalent.organization AS organization, {siren: siren,
                sources: [registry {.*, locator: equivalent.locator, nature: 'legal-register'}] +
                    original.attestation.sources + equivalent.attestation.sources} AS legalIdentity,
                equivalent.attestation.roles AS documentaryRoles
        }
        """;

    private static string CareerRoleSiren(string siren) => $$"""
        EXISTS {
            MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
                -[recordProof:SUPPORTED_BY]->(document)
            WHERE {{AttestedOrganizationSiren}} = {{siren}} AND {{DocumentedSirenProof}}
                AND (recordProof.attestedSiren IS NULL OR recordProof.positionId = position.id)
        }
        """;

    private static string CareerRoleLegalIdentity(bool documentaryAlreadyRead = false) => $$"""
        CALL (organization, record, document, position{{(documentaryAlreadyRead ? ", documentaryIdentity, hasLegalRegistration" : "")}}) {
            {{(documentaryAlreadyRead ? "WITH * WHERE hasLegalRegistration AND documentaryIdentity IS NULL" : "")}}
            CALL (organization, record, document, position) {
                MATCH (record)-[recordProof:SUPPORTED_BY {positionId: position.id}]->(document)
                WHERE recordProof.attestedSiren IS NOT NULL
                {{BiographyLegalIdentity}}
                UNION ALL
                {{DocumentaryEmployerLegalIdentity(forRole: true)}}
            }
            RETURN CASE WHEN count(DISTINCT entry.siren) = 1 THEN head(collect(entry)) END AS roleLegalIdentity
        }
        """;

    public Task<Dictionary<string, object?>[]> OrganizationCareersAsync(
        string id, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            $$"""
            MATCH (target:Organization {id: $id})
            {{CareerOrganizationEquivalents}}
            WITH *, EXISTS {
                MATCH (organization)-[:REGISTERED_AS]->(:SourceDocument {connector: 'entreprises', imported: true})
            } AS hasLegalRegistration
            MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[:SUPPORTED_BY]->(document:SourceDocument)
            WHERE record.documentId = document.id AND EXISTS {
                MATCH (state:SourceState {id: document.connector})
                WHERE NOT coalesce(state.internalOnly, false)
                    AND document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
            }
                AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
            WITH DISTINCT organization, legalIdentity, documentaryRoles, hasLegalRegistration, record, document
            CALL (organization, document) {
                MATCH (organization)<-[relation:AT]-(position:Position)-[proof:SUPPORTED_BY]->(document)
                MATCH (position)<-[:HELD]-(person:Person)
                WHERE {{VisiblePosition}} AND trim(proof.locator) <> ''
                RETURN person, position, proof
            }
            WITH *, head([role IN documentaryRoles WHERE role.position = position AND role.document = document |
                role.legalIdentity]) AS documentaryIdentity
            WHERE legalIdentity IS NULL OR documentaryIdentity IS NOT NULL OR {{CareerRoleSiren("legalIdentity.siren")}}
            OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
            {{CareerRoleLegalIdentity(documentaryAlreadyRead: true)}}
            WITH person, position, organization,
                coalesce(documentaryIdentity, roleLegalIdentity, legalIdentity) AS legalIdentity,
                {{PersonEntity}} AS personEntity,
                {{OrganizationEntity}} AS organizationEntity, document.publishedAt AS observedAt,
                coalesce(proof.title, position.title) AS title, coalesce(proof.sector, position.sector) AS sector,
                coalesce(proof.startDate, position.startDate) AS startDate, coalesce(proof.endDate, position.endDate) AS endDate,
                {{PositionEvidence}} AS evidence
            ORDER BY observedAt DESC, evidence.id, evidence.locator, personEntity.name, organizationEntity.name
            WITH person, position, organization, legalIdentity, title, sector, startDate, endDate,
                head(collect({person: personEntity, organization: organizationEntity, observedAt: observedAt})) AS latest,
                collect(DISTINCT evidence) AS sources
            RETURN position { .id, title: title, .status, sector: sector, .kind, startDate: startDate,
                startPrecision: CASE size(startDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' END,
                endDate: endDate,
                endPrecision: CASE size(endDate) WHEN 4 THEN 'year' WHEN 7 THEN 'month' WHEN 10 THEN 'day' END,
                .dateConflict, observedAt: latest.observedAt, person: latest.person, organization: latest.organization,
                sources: sources, legalIdentity: legalIdentity } AS data
            ORDER BY data.startDate IS NULL, data.startDate DESC, data.observedAt DESC,
                data.person.id, data.id, data.organization.id, data.endDate, data.title, data.sector
            SKIP $skip LIMIT $limit
            """, new { id, skip, limit }, token);
}
