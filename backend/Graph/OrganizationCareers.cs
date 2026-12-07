namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string CurrentOrganizationSirens => $$"""
        MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document:SourceDocument)
        WITH DISTINCT organization, record, recordProof, document
        WHERE {{DocumentedSirenProof}}
            AND EXISTS {
                MATCH (state:SourceState)
                WHERE NOT coalesce(state.internalOnly, false)
                    AND document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
            }
            AND NOT coalesce(record.isDirectory, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        RETURN collect(DISTINCT {{AttestedOrganizationSiren}}) AS sirens, collect(DISTINCT record.siret) AS sirets,
            reduce(sources = [], evidence IN collect(DISTINCT CASE WHEN {{AttestedOrganizationSiren}} IS NOT NULL
                AND coalesce(recordProof.locator, record.locator) IS NOT NULL
                THEN [{{OrganizationEvidence}}] + {{BiographyIdentifierEvidence}} END) | sources + evidence) AS sirenEvidence
        """;

    private static string CareerOrganizationEquivalents => $$"""
        WHERE NOT EXISTS { MATCH (:Withdrawal {id: target.id}) }
        CALL (target) {
            RETURN target AS organization, null AS legalIdentity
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
            WITH DISTINCT target, registry, siren
            MATCH (equivalent:Organization)-[identity:REGISTERED_AS {siren: siren}]->(registry)
            WHERE equivalent <> target AND trim(identity.locator) <> ''
            CALL (target, equivalent, siren) {
                UNWIND [target, equivalent] AS organization
                CALL (organization) {
                    {{CurrentOrganizationSirens}}
                }
                WITH organization, sirens, sirets, sirenEvidence
                WHERE sirens = [siren] AND size(sirets) = 0 AND size(sirenEvidence) > 0
                WITH sirenEvidence ORDER BY organization <> target
                RETURN collect(sirenEvidence) AS attestation
            }
            WITH equivalent AS organization, registry, siren, identity, attestation
            WHERE size(attestation) = 2
            RETURN DISTINCT organization, {siren: siren,
                sources: [registry {.*, locator: identity.locator, nature: 'legal-register'}] +
                    attestation[0] + attestation[1]} AS legalIdentity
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

    private static string CareerRoleLegalIdentity => $$"""
        CALL (organization, record, document, position) {
            CALL (organization, record, document, position) {
                MATCH (record)-[recordProof:SUPPORTED_BY {positionId: position.id}]->(document)
                WHERE recordProof.attestedSiren IS NOT NULL
                {{BiographyLegalIdentity}}
                UNION ALL
                {{DocumentaryEmployerLegalIdentity("AND candidateDocument = document AND candidatePosition = position")}}
            }
            RETURN head(collect(entry)) AS roleLegalIdentity
        }
        """;

    public Task<Dictionary<string, object?>[]> OrganizationCareersAsync(
        string id, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            $$"""
            MATCH (target:Organization {id: $id})
            {{CareerOrganizationEquivalents}}
            {{ActiveSnapshot}}
            MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})-[:SUPPORTED_BY]->(document)
            MATCH (person:Person)-[:HELD]->(position:Position)-[relation:AT]->(organization)
            MATCH (position)-[proof:SUPPORTED_BY]->(document)
            WHERE {{VisiblePosition}} AND trim(proof.locator) <> ''
                AND NOT coalesce(state.internalOnly, false)
                AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
                AND (legalIdentity IS NULL OR {{CareerRoleSiren("legalIdentity.siren")}})
            OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
            {{CareerRoleLegalIdentity}}
            WITH person, position, organization,
                coalesce(roleLegalIdentity, legalIdentity) AS legalIdentity,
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
