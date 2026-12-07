namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string ActiveSnapshot =
        "MATCH (state:SourceState) " +
        "UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS activeDocumentId " +
        "MATCH (document:SourceDocument {id: activeDocumentId})\n";

    private const string PublicActiveSnapshot = ActiveSnapshot + """
        WHERE NOT coalesce(state.internalOnly, false) AND NOT coalesce(document.internalOnly, false)
            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }

        """;

    private const string PositionEvidence =
        "document {.*, externalId: coalesce(proof.externalId, document.externalId), version: proof.version, " +
        "filedAt: proof.filedAt, locator: proof.locator, locators: proof.locators, nature: proof.nature, recordUrl: record.recordUrl, " +
        "declaredRetained: proof.declaredRetained, " +
        "publishedAt: coalesce(proof.publishedAt, document.publishedAt), references: proof.references, excerpt: proof.excerpt}";

    private const string OrganizationEvidence = $$"""
        document {.*, externalId: coalesce(recordProof.externalId, document.externalId), version: recordProof.version,
            filedAt: recordProof.filedAt,
            locator: CASE WHEN document.connector = 'decp' THEN {{ProcurementOrganizationLocator}}
                ELSE coalesce(recordProof.locator, record.locator) END,
            locators: CASE WHEN coalesce(document.connector, '') <> 'decp' THEN record.locators END,
            nature: coalesce(recordProof.nature, 'observed'), recordUrl: record.recordUrl}
        """;

    private const string VisibleOrganization =
        "NOT EXISTS { MATCH (:Withdrawal {id: organization.id}) }";

    // Older biographies identify the organization through the record proof for that position and document.
    private static string PositionOrganization(string position, string relation, string organization, string document = "document") => $$"""
        ({{relation}}.documentId = {{document}}.id OR ({{relation}} IS NOT NULL AND {{relation}}.documentId IS NULL AND (
            NOT {{position}}.id STARTS WITH 'biographies:position:' OR (
                NOT EXISTS { MATCH ({{position}})-[:AT {documentId: {{document}}.id}]->(:Organization) }
                AND EXISTS {
                    MATCH ({{organization}})-[:DESCRIBED_BY]->(:OrganizationRecord)
                        -[:SUPPORTED_BY {positionId: {{position}}.id}]->({{document}})
                }
            )
        )) OR (
            {{organization}} IS NULL AND {{document}}.connector = 'hatvp' AND {{position}}.kind = 'elected_mandate'
            AND NOT EXISTS { MATCH ({{position}})-[:AT]->(:Organization) }
        ))
        AND NOT EXISTS {
            MATCH ({{position}})-[legacyMandateProof:SUPPORTED_BY]->({{document}})
            WHERE {{document}}.connector = 'hatvp' AND {{position}}.kind = 'public_mandate'
                AND legacyMandateProof.locator ENDS WITH '/general'
        }
        """;

    private static string PositionNotWithdrawn(string position) => $$"""
        none(id IN [{{position}}.id, {{position}}.legacyId, {{position}}.previousId] + coalesce({{position}}.biographyAliases, [])
            WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        AND none(id IN coalesce({{position}}.biographyWithdrawalKeys, []) WHERE EXISTS {
            MATCH (withdrawal:Withdrawal {id: id}) WHERE coalesce(withdrawal.biographyRoleWide, true)
        })
        """;

    private static readonly string VisiblePosition = PositionVisibility("person", "position", "relation", "organization", "document");

    private static string PositionVisibility(string person, string position, string relation, string organization, string document) => $$"""
        {{PositionNotWithdrawn(position)}}
        AND none(id IN [{{person}}.id, {{organization}}.id]
            WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        AND NOT EXISTS {
            MATCH ({{position}})-[:DECLARED_IN]->(declaration:Declaration)
            MATCH (:Withdrawal {id: declaration.id})
        }
        AND {{VisibleHatvpMandate(position + ".mandateGroupId", position + ".id")}}
        AND {{PositionOrganization(position, relation, organization, document)}}
        """;

    private const string PersonPositionOrganizationMatch = """
        OPTIONAL MATCH (position)-[relation:AT]->(organization:Organization)
            -[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
        WITH *
        """;

    private static readonly string VisibleRecordProof = $$"""
        (recordProof.positionId IS NULL OR EXISTS {
            MATCH (person:Person)-[:HELD]->(position:Position {id: recordProof.positionId})-[relation:AT]->(organization)
            MATCH (position)-[:SUPPORTED_BY]->(document)
            WHERE {{VisiblePosition}}
        })
        AND (coalesce(document.connector, '') <> 'decp' OR {{VisibleProcurementOrganizationProof}})
        """;

    private const string OrganizationEntity =
        "organization { .id, name: record.name, kind: 'organization', subtitle: record.type }";

    private const string PersonEntity = "person { .id, name: coalesce(nameProof.name, person.name), kind: 'person' }";

    private static string VisibleLegalDocument(string document) => $$"""
        NOT EXISTS {
            MATCH (legal:LegalIdentityState {siren: {{document}}.externalId})
            WHERE legal.restrictedSequence IS NOT NULL AND (
                legal.diffusionRestricted OR NOT EXISTS {
                    MATCH (legal)-[authorization:AUTHORIZES_LEGAL_DOCUMENT]->({{document}})
                    WHERE authorization.sequence > legal.restrictedSequence
                }
            )
        }
        """;

    private static readonly string VisibleSourceDocument = $$"""
        NOT coalesce(document.internalOnly, false)
        AND (coalesce(document.connector, '') <> '{{Ingestion.AssembleeConnector.ArchiveSource}}' OR EXISTS {
            MATCH (archive:SourceState {id: '{{Ingestion.AssembleeConnector.ArchiveSource}}', currentDocumentId: document.id})
            WHERE NOT coalesce(archive.internalOnly, false)
                AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        })
        AND (document.connector IS NULL OR NOT document.connector IN ['biographies',
            '{{Ingestion.EcologieBiographyConnector.Source}}', '{{Ingestion.BercyBiographyConnector.Source}}'] OR EXISTS {
            MATCH (state:SourceState {id: document.connector})
            MATCH (person:Person)-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document)
            MATCH (position)-[relation:AT]->(organization:Organization)
            WHERE NOT coalesce(state.internalOnly, false) AND document.id IN state.currentDocumentIds
                AND {{VisiblePosition}}
        })
        AND (coalesce(document.connector, '') <> 'entreprises' OR {{VisibleLegalDocument("document")}})
        AND ({{IdentifierDocumentKey("document")}} IS NULL OR ({{VisibleIdentifierDocument("document")}}))
        """;

    public async Task<Dictionary<string, object?>[]> SearchAsync(
        string query, string? kind, bool roots, int skip, int limit, CancellationToken cancellationToken,
        string? source = null, string? career = null, string? organizationId = null, CareerSearchFilters? careerFilters = null) =>
        career is null ? await MapsAsync(
            $$"""
            CALL () {
                {{PublicActiveSnapshot}}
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
                WITH organization, record, document, recordProof
                ORDER BY coalesce(document.publishedAt, document.collectedAt) DESC, document.id DESC
                WITH organization, collect({ name: coalesce(record.name, record.externalId), type: record.type,
                    directory: record.isDirectory, evidence: {{OrganizationEvidence}} })[0] AS hit
                RETURN organization.id AS id, hit.name AS name, 'organization' AS kind,
                    CASE WHEN hit.directory THEN 'Rubrique de l’annuaire' ELSE hit.type END AS subtitle,
                    [hit.evidence] AS sources
                UNION
                {{PublicActiveSnapshot}}
                MATCH (person:Person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
                WHERE ($kind IS NULL OR $kind = 'person') AND ($source IS NULL OR state.id = $source)
                OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
                WITH person, proof, position, document, nameProof
                WHERE toLower(coalesce(nameProof.name, person.searchName)) CONTAINS $query
                {{PersonPositionOrganizationMatch}}
                WHERE {{VisiblePosition}}
                WITH person, proof, position, document, record, coalesce(nameProof.name, person.name) AS name
                ORDER BY coalesce(proof.startDate, position.startDate) DESC, position.id
                WITH person, collect({name: name,
                    subtitle: coalesce(proof.title, position.title), evidence: {{PositionEvidence}}
                })[0] AS hit
                RETURN person.id AS id, hit.name AS name, 'person' AS kind,
                    hit.subtitle AS subtitle, [hit.evidence] AS sources
                UNION
                MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[:ESTABLISHED_BY]->(text:LegalText)
                MATCH (decision)-[proof:SUPPORTED_BY]->(document:SourceDocument {connector: 'jorf', imported: true})
                WHERE ($kind IS NULL OR $kind = 'person') AND toLower(person.searchName) CONTAINS $query
                    AND ($source IS NULL OR $source = 'jorf')
                    AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                    AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                WITH person, proof, text, document ORDER BY document.publishedAt DESC, document.id
                WITH person, collect({ subtitle: proof.title, evidence: {{JorfEvidence}} })[0] AS hit
                RETURN person.id AS id, person.name AS name, 'person' AS kind,
                    hit.subtitle AS subtitle, [hit.evidence] AS sources
            }
            WITH id, name, kind, subtitle, sources
            ORDER BY CASE WHEN toLower(name) = $query THEN 0 ELSE 1 END,
                     CASE WHEN toLower(name) STARTS WITH $query THEN 0 ELSE 1 END, toLower(name), id
            SKIP $skip LIMIT $limit
            RETURN {id: id, name: name, kind: kind, subtitle: subtitle, sources: sources} AS data
            """,
            new { query, kind, roots, skip, limit, source }, cancellationToken)
            : kind == "organization" ? []
            : career == "institutional" ? await SearchInstitutionalCareersAsync(query, skip, limit, cancellationToken, organizationId, careerFilters)
            : await SearchCareersAsync(query, career, skip, limit, cancellationToken, organizationId, careerFilters);

    private static string VisibleOrganizationRecords => PublicActiveSnapshot + $$"""
        MATCH (organization:Organization {id: $id})-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
        WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}}
        """;

    public async Task<bool> OrganizationExistsAsync(string id, CancellationToken token) =>
        (await ExecuteAsync(VisibleOrganizationRecords + "\nRETURN organization.id LIMIT 1",
            new { id }, write: false, token)).Count > 0;

    public Task<Dictionary<string, object?>?> OrganizationAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync(VisibleOrganizationRecords + "\n" +
            $$"""
            WITH state, organization, record, document, recordProof ORDER BY recordProof.positionId
            WITH state, organization, record, document, collect(recordProof)[0] AS mentionProof
            ORDER BY coalesce(document.publishedAt, document.collectedAt) DESC, document.id DESC LIMIT 1
            {{DocumentedOrganizationIdentity}}
            WITH state, organization, record, document, mentionProof AS recordProof, documentedIdentity,
                coalesce(record.siren, documentedIdentity.siren) AS siren
            RETURN organization {
                .id, name: coalesce(record.name, record.externalId), kind: 'organization',
                subtitle: CASE WHEN record.isDirectory THEN 'Rubrique de l’annuaire' ELSE record.type END,
                isDirectory: coalesce(record.isDirectory, false), acronym: record.acronym,
                mission: record.mission, website: record.website, siren: siren, siret: record.siret,
                municipalityCode: record.municipalityCode,
                formerNames: record.formerNames, sectors: record.sectors, lobbyingCategories: record.lobbyingCategories,
                lobbyingOrganization: head(COLLECT {
                    MATCH (registry:SourceState {id: 'lobbying'})
                    MATCH (publication:SourceDocument {id: registry.currentDocumentId, connector: 'lobbying', imported: true})
                        <-[proof:SUPPORTED_BY]-(declaration:OrganizationRecord {siren: siren})<-[:DESCRIBED_BY]-(declarant:Organization)
                    WHERE declaration.documentId = publication.id AND declarant <> organization AND trim(proof.locator) <> ''
                        AND NOT coalesce(state.internalOnly, false) AND NOT coalesce(registry.internalOnly, false)
                        AND NOT EXISTS { MATCH (:Withdrawal {id: declarant.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: declaration.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: publication.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: siren}) }
                    RETURN declarant {.id, name: declaration.name, kind: 'organization'} AS entry
                    ORDER BY declarant.id LIMIT 1
                }),
                sources: [{{OrganizationEvidence}}],
                legalIdentity: coalesce(documentedIdentity, head(COLLECT {
                    MATCH (organization)-[identity:REGISTERED_AS]->(registry:SourceDocument {imported: true})
                    WHERE identity.siren = record.siren
                        AND {{VisibleLegalDocument("registry")}}
                        AND NOT EXISTS {
                            MATCH (legal:LegalIdentityState {siren: record.siren})
                            WHERE legal.currentDocumentId <> registry.id
                        }
                    RETURN identity {.*, organizationSector: CASE WHEN EXISTS {
                        MATCH (legal:LegalIdentityState {siren: record.siren, currentDocumentId: registry.id})
                            -[:AUTHORIZES_LEGAL_DOCUMENT]->(registry)
                        WHERE NOT coalesce(state.internalOnly, false) AND document.connector = state.id
                            AND registry.connector = 'entreprises' AND registry.externalId = record.siren
                            AND NOT coalesce(legal.diffusionRestricted, false)
                            AND (legal.projectedOrganizations IS NULL OR organization.id IN legal.projectedOrganizations)
                            AND trim(identity.locator) <> ''
                            AND {{DocumentedSirenProof}}
                            AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
                            AND NOT EXISTS { MATCH (:Withdrawal {id: record.siren}) }
                            AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
                            AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                        } THEN {{RegisteredOrganizationSector("identity.legalForm")}} END,
                        sources: [registry {.*, locator: identity.locator, nature: 'legal-register'}]} AS entry
                    ORDER BY coalesce(identity.lastObservedAt, registry.collectedAt) DESC, registry.id LIMIT 1
                })),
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
                    MATCH (person:Person)-[:HELD]->(position:Position)-[relation:AT]->(organization)
                    MATCH (position)-[proof:SUPPORTED_BY]->(document)
                    WHERE {{VisiblePosition}}
                    OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
                    RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
                        startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
                        endDate: coalesce(proof.endDate, position.endDate), .endPrecision,
                        dateConflict: coalesce(proof.dateConflict, position.dateConflict),
                        observedAt: document.publishedAt,
                        person: {{PersonEntity}}, sources: [{{PositionEvidence}}]} AS entry
                    ORDER BY entry.person.name, entry.id LIMIT 100
                }
            } AS data
            """, new { id }, cancellationToken);

    private const string HasDeclaredProfession = """
        document.connector = 'assemblee' AND nameProof.declaredProfession IS NOT NULL
        AND nameProof.professionLocator IS NOT NULL AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        AND EXISTS {
            MATCH (assembly:SourceState {id: 'assemblee', currentDocumentId: document.id})
            WHERE NOT coalesce(assembly.internalOnly, false)
        }
        """;

    private const string DeclaredProfession = """
        {label: nameProof.declaredProfession, evidence: document {.*, locator: nameProof.professionLocator, nature: 'declaration'}}
        """;

    public Task<Dictionary<string, object?>?> PersonAsync(string id, CancellationToken cancellationToken) =>
        id.StartsWith("canonical:person:", StringComparison.Ordinal) ? ReadCanonicalPersonAsync(id, cancellationToken) :
        id.StartsWith("jorf:", StringComparison.Ordinal) ? JorfPersonAsync(id, cancellationToken) :
        SingleMapAsync(
            PublicActiveSnapshot +
            $$"""
            MATCH (person:Person {id: $id})
            OPTIONAL MATCH (person)-[nameProof:SUPPORTED_BY]->(document)
            WITH person, document, nameProof, coalesce(nameProof.name, person.name) AS name, COLLECT {
                MATCH (person)-[:HELD]->(position:Position)-[proof:SUPPORTED_BY]->(document)
                {{PersonPositionOrganizationMatch}}
                WHERE {{VisiblePosition}}
                RETURN position { .id, title: coalesce(proof.title, position.title), .status, .sector, .kind,
                    startDate: coalesce(proof.startDate, position.startDate), .startPrecision,
                    endDate: coalesce(proof.endDate, position.endDate), .endPrecision,
                    dateConflict: coalesce(proof.dateConflict, position.dateConflict),
                    observedAt: document.publishedAt,
                    organization: {{OrganizationEntity}}, sources: [{{PositionEvidence}}]} AS entry
                ORDER BY entry.observedAt DESC, entry.id LIMIT 100
            } AS positions
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                AND (size(positions) > 0 OR (document.connector = 'hatvp' AND EXISTS {
                    MATCH (person)-[:DECLARED]->(declaration:Declaration)-[:SUPPORTED_BY]->(document)
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: declaration.id}) }
                }))
            WITH person, name, positions, document,
                CASE WHEN {{HasDeclaredProfession}} THEN {{DeclaredProfession}} END AS profession
            ORDER BY document.connector = 'assemblee' DESC, document.collectedAt DESC, document.id
            WITH person, head(collect(name)) AS name, collect(profession) AS professions,
                reduce(entries = [], batch IN collect(positions) | entries + batch) AS positions
            RETURN person { .id, name: name, kind: 'person', .resolutionStatus, positions: positions[..100],
                declaredProfessions: professions } AS data
            """, new { id }, cancellationToken);

    public Task<Dictionary<string, object?>?> StatisticsAsync(CancellationToken cancellationToken) =>
        SingleMapAsync(
            $$"""
            RETURN {
                organizations: COUNT {
                    {{PublicActiveSnapshot}}
                    MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                    WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}} AND NOT coalesce(record.isDirectory, false)
                    RETURN DISTINCT organization
                },
                directories: COUNT {
                    {{PublicActiveSnapshot}}
                    MATCH (organization:Organization)-[:DESCRIBED_BY]->(:OrganizationRecord {isDirectory: true})-[:SUPPORTED_BY]->(document)
                    WHERE {{VisibleOrganization}}
                },
                persons: COUNT {
                    {{PublicActiveSnapshot}}
                    MATCH (person:Person)-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document)
                    OPTIONAL MATCH (position)-[relation:AT]->(organization:Organization)
                    WITH * WHERE {{VisiblePosition}}
                    RETURN DISTINCT person
                    UNION
                    MATCH (person:Person)-[:SUBJECT_OF]->(decision:Decision)-[:SUPPORTED_BY]->(:SourceDocument {connector: 'jorf', imported: true})
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                        AND NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                    RETURN DISTINCT person
                },
                positions: COUNT {
                    {{PublicActiveSnapshot}}
                    MATCH (person:Person)-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(document)
                    OPTIONAL MATCH (position)-[relation:AT]->(organization:Organization)
                    WITH * WHERE {{VisiblePosition}}
                    RETURN DISTINCT position
                },
                hierarchyLinks: COUNT {
                    {{PublicActiveSnapshot}}
                    MATCH (organization:Organization)-[:PART_OF {documentId: document.id}]->(parent:Organization)
                    WHERE {{VisibleOrganization}} AND NOT EXISTS { MATCH (:Withdrawal {id: parent.id}) }
                },
                sources: COUNT {
                    MATCH (source:SourceState) WHERE source.lastSuccessfulAt IS NOT NULL AND NOT coalesce(source.internalOnly, false)
                }
            } AS data
            """, null, cancellationToken);

    public Task<Dictionary<string, object?>[]> FreshnessAsync(CancellationToken cancellationToken) =>
        MapsAsync(
            $$"""
            MATCH (state:SourceState)
            WHERE NOT coalesce(state.internalOnly, false) AND NOT state.id IN ['wikidata', 'cada', 'inpi', '{{Ingestion.SenatAgasConnector.Source}}']
            CALL (state) {
                MATCH (run:ImportRun {source: state.id})
                RETURN run ORDER BY run.startedAt DESC LIMIT 1
            }
            OPTIONAL MATCH (accepted:DomainEvent {idempotencyKey: state.id + ':' + toString(state.acceptedSequence),
                eventType: 'SourceSnapshotValidated', schemaVersion: 1})
            RETURN run { .source, .startedAt, .finishedAt, .status, .received, .valid, .rejected, .unresolved,
                .duplicates, .excluded, .contradictions, publishedAt: state.publishedAt, lastSuccessfulAt: state.lastSuccessfulAt,
                acceptedPublishedAt: CASE WHEN state.id = 'jorf' THEN state.acceptedPublishedAt ELSE accepted.sourcePublishedAt END,
                lastAcceptedAt: coalesce(accepted.recordedAt, state.lastAcceptedAt),
                projectionPending: CASE state.id
                    WHEN 'jorf' THEN coalesce(state.pendingProjections, 0) > 0
                    WHEN 'decp' THEN EXISTS {
                        MATCH (month:DecpMonth)
                        WHERE month.acceptedSequence > month.projectedSequence
                    }
                    WHEN 'entreprises' THEN EXISTS {
                        MATCH (legal:LegalIdentityState)
                        WHERE NOT EXISTS { MATCH (:ProcessedMessage {id: legal.acceptedEventId}) }
                    }
                    ELSE coalesce(state.acceptedSequence, 0) > coalesce(state.projectedSequence, 0) END } AS data
            ORDER BY run.source
            """, null, cancellationToken);

    public Task<Dictionary<string, object?>[]> SourcesAsync(
        int skip, int limit, CancellationToken cancellationToken) =>
        MapsAsync($$"""
            MATCH (document:SourceDocument {imported: true})
            WHERE {{VisibleSourceDocument}} AND (document.connector IN ['jorf', 'entreprises'] OR EXISTS {
                MATCH (state:SourceState)
                WHERE document.id IN coalesce(state.currentDocumentIds, [state.currentDocumentId])
                    OR document.id IN state.publicReferenceIds
            })
            RETURN document {.*} AS data ORDER BY document.id SKIP $skip LIMIT $limit
            """, new { skip, limit }, cancellationToken);

    public Task<Dictionary<string, object?>?> SourceAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync($$"""
            MATCH (document:SourceDocument {id: $id})
            WHERE ({{VisibleSourceDocument}} OR (
                document.connector = 'ecologie-biographies' AND EXISTS {
                    MATCH (state:SourceState {id: document.connector})
                    MATCH (person:Person)-[:HELD]->(historical:Position)-[citation:SUPPORTED_BY|CITES_BIOGRAPHY_NOTICE]->(document)
                    MATCH (person)-[:HELD]->(position:Position)-[:SUPPORTED_BY]->(current:SourceDocument)
                    MATCH (position)-[:AT {documentId: current.id}]->(organization:Organization)
                    WHERE current.id IN state.currentDocumentIds
                        AND (position = historical OR historical.id IN position.biographyAliases)
                        AND (type(citation) = 'CITES_BIOGRAPHY_NOTICE' OR position.biographyPeriods IS NULL OR
                            coalesce(citation.startDate, '') + '|' + coalesce(citation.endDate, '') IN position.biographyPeriods)
                        AND {{PositionNotWithdrawn("position")}} AND {{VisibleOrganization}}
                        AND NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
                }
            )) AND (document.connector IS NULL OR document.connector <> 'hatvp' OR
                EXISTS { MATCH (:SourceState {id: 'hatvp', currentDocumentId: document.id}) })
                AND (document.imported = true OR (document.connector = 'jorf' AND {{JorfArchiveAccepted}}
                    AND EXISTS {
                        MATCH (current:SourceDocument {connector: 'jorf', sha256: document.sha256, imported: true})
                        WHERE {{JorfCovers("current", "document")}}
                            AND coalesce(current.extractionVersion, 1) >= coalesce(document.extractionVersion, 1)
                    }))
            RETURN document {.*} AS data
            """, new { id }, cancellationToken);

    public async Task WithdrawAsync(string id, string reason, string now, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("publication.withdraw");
        if (id.StartsWith(AssembleeCollaborationIdPrefix, StringComparison.Ordinal))
        {
            await WithdrawCollaborationAsync(Ingestion.AssembleeConnector.Source, id, reason, now, cancellationToken);
            return;
        }
        if (id.StartsWith(AgasCollaborationIdPrefix, StringComparison.Ordinal))
        {
            await WithdrawCollaborationAsync(Ingestion.SenatAgasConnector.Source, id, reason, now, cancellationToken);
            return;
        }

        var voteId = await ResolveVoteWithdrawalIdAsync(id, cancellationToken);
        if (voteId is not null)
        {
            await ExecuteAsync(
                """
                MERGE (withdrawal:Withdrawal {id: $id})
                ON CREATE SET withdrawal.createdAt = $now, withdrawal.reason = $reason
                """, new { id = voteId, reason, now }, write: true, cancellationToken);
            return;
        }

        var bodaccId = id.Split(':') is [var source, var notice] && source.Equals("bodacc", StringComparison.OrdinalIgnoreCase)
            ? "bodacc:" + notice.ToUpperInvariant() : null;
        var depositId = id.Split(':') is ["comptes-associations", var deposit] ? deposit : null;
        var result = await ExecuteAsync(
            $$"""
            CALL () {
                MATCH (state:SourceState {id: 'ecologie-biographies'})
                WHERE $id STARTS WITH 'biographies:position:ecologie-'
                SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            }
            {{(id.StartsWith(Ingestion.SenatConnector.Source + ":", StringComparison.Ordinal) ? LockSenatForAgas : "")}}
            CALL () {
                MATCH (target {id: $id})
                WHERE target:Person OR target:Position OR target:Organization OR target:Declaration OR
                    target:Decision OR target:CanonicalPerson OR target:PublicContract OR target:PublicContractVersion OR
                    target:PublicContractModification OR target:LobbyingExercise OR target:LobbyingActivity
                    OR target:EthicsOpinion OR target:Recusal OR target:Amendment
                    OR (target:SourceDocument AND EXISTS {
                        MATCH (source)-[:IDENTIFIER_SUPPORTED_BY]->(target)
                        WHERE source:OrganizationRecord OR (source:SyncCheck AND source.source STARTS WITH '{{HatvpBodaccSource}}:')
                    })
                RETURN coalesce({{IdentifierDocumentKey("target")}}, target.stableId, target.id) AS targetId
                UNION
                MATCH (source)-[:IDENTIFIER_SUPPORTED_BY]->(target:SourceDocument)
                WHERE target.id STARTS WITH ($bodaccId + ':')
                    AND (source:OrganizationRecord OR (source:SyncCheck AND source.source STARTS WITH '{{HatvpBodaccSource}}:'))
                RETURN DISTINCT $bodaccId AS targetId
                UNION
                MATCH (:OrganizationRecord)-[:IDENTIFIER_SUPPORTED_BY]->(target:SourceDocument {externalId: $depositId})
                WHERE target.id STARTS WITH 'comptes-associations:'
                RETURN DISTINCT 'comptes-associations:' + $depositId AS targetId
                UNION
                MATCH (amendment:Amendment {stableId: $id}) RETURN amendment.stableId AS targetId
                UNION
                MATCH (:UnresolvedVote {personId: $id}) RETURN DISTINCT $id AS targetId
                UNION
                WITH $id AS id WHERE id STARTS WITH 'biographies:position:ecologie-'
                MATCH (:Person {id: 'biographies:person:' + split(id, ':')[2]})-[:HELD]->(position:Position)
                WHERE id IN position.biographyAliases OR id IN position.biographyWithdrawalKeys
                RETURN DISTINCT id AS targetId
            }
            MERGE (withdrawal:Withdrawal {id: targetId})
            ON CREATE SET withdrawal.createdAt = $now, withdrawal.reason = $reason
            WITH targetId, withdrawal
            {{WithdrawHatvpMandate}}
            WITH targetId, withdrawal
            CALL (withdrawal) {
                WITH withdrawal WHERE withdrawal.id STARTS WITH 'biographies:position:ecologie-'
                MATCH (:Person {id: 'biographies:person:' + split(withdrawal.id, ':')[2]})-[:HELD]->(position:Position)
                WHERE withdrawal.id IN position.biographyWithdrawalKeys
                WITH DISTINCT withdrawal
                SET withdrawal.biographyRoleWide = true
            }
            CALL (targetId) {
                {{QueueWithdrawnIdentityCandidates}}
            }
            RETURN withdrawal.id AS id
            """,
            new { id, bodaccId, depositId, reason, now }, write: true, cancellationToken);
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
