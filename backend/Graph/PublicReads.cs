namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string ActiveSnapshot =
        "MATCH (state:SourceState) " +
        "MATCH (document:SourceDocument {id: state.currentDocumentId})\n";

    private const string PositionEvidence =
        "document {.*, externalId: coalesce(proof.externalId, document.externalId), version: proof.version, " +
        "filedAt: proof.filedAt, locator: proof.locator, nature: proof.nature, recordUrl: record.recordUrl, references: proof.references}";

    private const string OrganizationEvidence =
        "document {.*, externalId: coalesce(recordProof.externalId, document.externalId), version: recordProof.version, " +
        "filedAt: recordProof.filedAt, locator: coalesce(recordProof.locator, record.locator), " +
        "nature: coalesce(recordProof.nature, 'observed'), recordUrl: record.recordUrl}";

    private const string VisibleOrganization =
        "NOT EXISTS { MATCH (:Withdrawal {id: organization.id}) }";

    private const string VisiblePosition =
        "NOT EXISTS { MATCH (:Withdrawal {id: position.id}) } AND " +
        "NOT EXISTS { MATCH (:Withdrawal {id: person.id}) } AND " +
        "NOT EXISTS { MATCH (position)-[:DECLARED_IN]->(declaration:Declaration) " +
        "MATCH (:Withdrawal {id: declaration.id}) } AND " + VisibleOrganization;

    private const string VisibleRecordProof =
        "(recordProof.positionId IS NULL OR EXISTS { " +
        "MATCH (person:Person)-[:HELD]->(position:Position {id: recordProof.positionId}) WHERE " + VisiblePosition + " })";

    private const string OrganizationEntity =
        "organization { .id, name: record.name, kind: 'organization', subtitle: record.type }";

    private const string PersonEntity = "person { .id, .name, kind: 'person' }";

    public async Task<Dictionary<string, object?>[]> SearchAsync(
        string query, string? kind, bool roots, int skip, int limit, CancellationToken cancellationToken,
        string? source = null) =>
        await MapsAsync(
            $$"""
            CALL () {
                {{ActiveSnapshot}}
                MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                WHERE ($kind IS NULL OR $kind = 'organization') AND toLower(record.searchName) CONTAINS $query
                    AND ($source IS NULL OR state.id = $source)
                    AND {{VisibleOrganization}} AND {{VisibleRecordProof}}
                    AND (NOT $roots OR (state.id = 'dila' AND NOT EXISTS {
                        MATCH (organization)-[:PART_OF {documentId: document.id}]->(parent:Organization)
                        WHERE NOT EXISTS { MATCH (:Withdrawal {id: parent.id}) }
                    }))
                WITH organization, record, document, recordProof ORDER BY recordProof.positionId
                WITH organization, record, document, collect(recordProof)[0] AS recordProof
                RETURN organization.id AS id, record.name AS name, 'organization' AS kind,
                    CASE WHEN record.isDirectory THEN 'Rubrique de l’annuaire' ELSE record.type END AS subtitle,
                    {{OrganizationEvidence}} AS evidence
                UNION
                {{ActiveSnapshot}}
                MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
                MATCH (position)-[:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
                WHERE ($kind IS NULL OR $kind = 'person') AND toLower(person.searchName) CONTAINS $query
                    AND ($source IS NULL OR state.id = $source)
                    AND {{VisiblePosition}}
                WITH person, collect({ subtitle: position.title, evidence: {{PositionEvidence}} })[0] AS match
                RETURN person.id AS id, person.name AS name, 'person' AS kind,
                    match.subtitle AS subtitle, match.evidence AS evidence
                UNION
                MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[:ESTABLISHED_BY]->(text:LegalText)
                MATCH (decision)-[proof:SUPPORTED_BY]->(document:SourceDocument {connector: 'jorf', imported: true})
                WHERE ($kind IS NULL OR $kind = 'person') AND toLower(person.searchName) CONTAINS $query
                    AND ($source IS NULL OR $source = 'jorf')
                    AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                    AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                WITH person, proof, text, document ORDER BY document.publishedAt DESC, document.id
                WITH person, collect({ subtitle: proof.title, evidence: {{JorfEvidence}} })[0] AS match
                RETURN person.id AS id, person.name AS name, 'person' AS kind,
                    match.subtitle AS subtitle, match.evidence AS evidence
            }
            WITH id, name, kind, subtitle, evidence
            ORDER BY CASE WHEN toLower(name) = $query THEN 0 ELSE 1 END,
                     CASE WHEN toLower(name) STARTS WITH $query THEN 0 ELSE 1 END, toLower(name), id
            SKIP $skip LIMIT $limit
            RETURN {id: id, name: name, kind: kind, subtitle: subtitle, sources: [evidence]} AS data
            """,
            new { query, kind, roots, skip, limit, source }, cancellationToken);

    public Task<Dictionary<string, object?>?> OrganizationAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization {id: $id})-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}}
            WITH organization, record, document, recordProof ORDER BY recordProof.positionId
            WITH organization, record, document, collect(recordProof)[0] AS recordProof
            RETURN organization {
                .id, name: record.name, kind: 'organization',
                subtitle: CASE WHEN record.isDirectory THEN 'Rubrique de l’annuaire' ELSE record.type END,
                isDirectory: coalesce(record.isDirectory, false), acronym: record.acronym,
                mission: record.mission, website: record.website, siren: record.siren, formerNames: record.formerNames,
                sources: [{{OrganizationEvidence}}],
                legalIdentity: head(COLLECT {
                    MATCH (organization)-[identity:REGISTERED_AS]->(registry:SourceDocument {imported: true})
                    WHERE identity.siren = record.siren
                    RETURN identity {.*, sources: [registry {.*, locator: identity.locator, nature: 'legal-register'}]} AS entry
                    ORDER BY coalesce(identity.lastObservedAt, registry.collectedAt) DESC, registry.id LIMIT 1
                }),
                parents: COLLECT {
                    MATCH (organization)-[relation:PART_OF {documentId: document.id}]->(parent:Organization)
                    MATCH (parent)-[:DESCRIBED_BY]->(related:OrganizationRecord {documentId: document.id})
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: parent.id}) }
                    RETURN parent {.id, name: related.name, kind: 'organization', subtitle: related.type,
                        directoryGrouping: coalesce(relation.isDirectoryGrouping, false),
                        sources: [document {.*, locator: relation.locator, nature: 'observed'}]} AS entity
                    ORDER BY entity.name, entity.id LIMIT 250
                },
                children: COLLECT {
                    MATCH (child:Organization)-[relation:PART_OF {documentId: document.id}]->(organization)
                    MATCH (child)-[:DESCRIBED_BY]->(related:OrganizationRecord {documentId: document.id})
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: child.id}) }
                    RETURN child {.id, name: related.name, kind: 'organization', subtitle: related.type,
                        directoryGrouping: coalesce(relation.isDirectoryGrouping, false),
                        sources: [document {.*, locator: relation.locator, nature: 'observed'}]} AS entity
                    ORDER BY entity.name, entity.id LIMIT 250
                },
                positions: COLLECT {
                    MATCH (person:Person)-[:HELD]->(position:Position)-[:AT]->(organization)
                    MATCH (position)-[proof:SUPPORTED_BY]->(document)
                    WHERE {{VisiblePosition}}
                    RETURN position { .id, .title, .status, .sector, .kind, .startDate, .startPrecision,
                        .endDate, .endPrecision, .dateConflict, observedAt: document.publishedAt,
                        person: {{PersonEntity}}, sources: [{{PositionEvidence}}]} AS entry
                    ORDER BY entry.person.name, entry.id LIMIT 100
                }
            } AS data
            """, new { id }, cancellationToken);

    public Task<Dictionary<string, object?>?> PersonAsync(string id, CancellationToken cancellationToken) =>
        id.StartsWith("jorf:", StringComparison.Ordinal) ? JorfPersonAsync(id, cancellationToken) :
        SingleMapAsync(
            ActiveSnapshot +
            $$"""
            MATCH (person:Person {id: $id})
            WITH person, COLLECT {
                MATCH (person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
                MATCH (position)-[:AT]->(organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
                WHERE {{VisiblePosition}}
                RETURN position { .id, .title, .status, .sector, .kind, .startDate, .startPrecision,
                    .endDate, .endPrecision, .dateConflict, observedAt: document.publishedAt,
                    organization: {{OrganizationEntity}}, sources: [{{PositionEvidence}}]} AS entry
                ORDER BY entry.observedAt DESC, entry.id LIMIT 100
            } AS positions
            WHERE size(positions) > 0
            RETURN person { .id, .name, kind: 'person', .resolutionStatus, positions: positions } AS data
            """, new { id }, cancellationToken);

    public Task<Dictionary<string, object?>?> StatisticsAsync(CancellationToken cancellationToken) =>
        SingleMapAsync(
            $$"""
            RETURN {
                organizations: COUNT {
                    {{ActiveSnapshot}}
                    MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                    WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}} AND NOT coalesce(record.isDirectory, false)
                    RETURN DISTINCT organization
                },
                directories: COUNT {
                    {{ActiveSnapshot}}
                    MATCH (organization:Organization)-[:DESCRIBED_BY]->(:OrganizationRecord {isDirectory: true})-[:SUPPORTED_BY]->(document)
                    WHERE {{VisibleOrganization}}
                },
                persons: COUNT {
                    {{ActiveSnapshot}}
                    MATCH (person:Person)-[:HELD]->(position:Position)-[:AT]->(organization:Organization)
                    MATCH (position)-[:SUPPORTED_BY]->(document) WHERE {{VisiblePosition}}
                    RETURN DISTINCT person
                    UNION
                    MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[:SUPPORTED_BY]->(:SourceDocument {connector: 'jorf', imported: true})
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                    RETURN DISTINCT person
                },
                positions: COUNT {
                    {{ActiveSnapshot}}
                    MATCH (person:Person)-[:HELD]->(position:Position)-[:AT]->(organization:Organization)
                    MATCH (position)-[:SUPPORTED_BY]->(document) WHERE {{VisiblePosition}}
                },
                hierarchyLinks: COUNT {
                    {{ActiveSnapshot}}
                    MATCH (organization:Organization)-[:PART_OF {documentId: document.id}]->(parent:Organization)
                    WHERE {{VisibleOrganization}} AND NOT EXISTS { MATCH (:Withdrawal {id: parent.id}) }
                },
                sources: COUNT { MATCH (source:SourceState) WHERE source.lastSuccessfulAt IS NOT NULL }
            } AS data
            """, null, cancellationToken);

    public Task<Dictionary<string, object?>[]> FreshnessAsync(CancellationToken cancellationToken) =>
        MapsAsync(
            """
            MATCH (state:SourceState)
            CALL (state) {
                MATCH (run:ImportRun {source: state.id})
                RETURN run ORDER BY run.startedAt DESC LIMIT 1
            }
            RETURN run { .source, .startedAt, .finishedAt, .status, .received, .valid, .rejected, .unresolved,
                .duplicates, .excluded, .contradictions, publishedAt: state.publishedAt, lastSuccessfulAt: state.lastSuccessfulAt } AS data
            ORDER BY run.source
            """, null, cancellationToken);

    public Task<Dictionary<string, object?>[]> SourcesAsync(
        int skip, int limit, CancellationToken cancellationToken) =>
        MapsAsync("""
            MATCH (document:SourceDocument {imported: true})
            WHERE document.connector IN ['jorf', 'entreprises'] OR EXISTS { MATCH (:SourceState {currentDocumentId: document.id}) }
            RETURN document {.*} AS data ORDER BY document.id SKIP $skip LIMIT $limit
            """, new { skip, limit }, cancellationToken);

    public Task<Dictionary<string, object?>?> SourceAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync("""
            MATCH (document:SourceDocument {id: $id, imported: true})
            WHERE document.connector IS NULL OR document.connector <> 'hatvp' OR
                EXISTS { MATCH (:SourceState {id: 'hatvp', currentDocumentId: document.id}) }
            RETURN document {.*} AS data
            """, new { id }, cancellationToken);

    public async Task WithdrawAsync(string id, string reason, string now, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("publication.withdraw");
        var result = await ExecuteAsync(
            """
            MATCH (target {id: $id})
            WHERE target:Person OR target:Position OR target:Organization OR target:Declaration OR target:Decision
            MERGE (withdrawal:Withdrawal {id: $id})
            ON CREATE SET withdrawal.createdAt = $now, withdrawal.reason = $reason
            RETURN withdrawal.id AS id
            """,
            new { id, reason, now }, write: true, cancellationToken);
        if (result.Count == 0)
        {
            throw new ArgumentException("Identifiant de fait ou de fiche inconnu.");
        }
    }

    private async Task<Dictionary<string, object?>?> SingleMapAsync(
        string cypher, object? parameters, CancellationToken cancellationToken)
    {
        var rows = await MapsAsync(cypher, parameters, cancellationToken);
        return rows.SingleOrDefault();
    }

    private async Task<Dictionary<string, object?>[]> MapsAsync(
        string cypher, object? parameters, CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(cypher, parameters, write: false, cancellationToken);
        return rows.Select(row => new Dictionary<string, object?>(
            (IDictionary<string, object?>)row["data"])).ToArray();
    }
}
