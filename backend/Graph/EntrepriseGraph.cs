using System.Diagnostics;
using System.Globalization;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string AttestedOrganizationSiren = "coalesce(record.siren, recordProof.attestedSiren)";

    private static string RegisteredOrganizationSector(string legalForm) => $$"""
        CASE
            WHEN {{legalForm}} =~ '7[1-4][0-9]{2}'
                OR {{legalForm}} IN ['4110', '4120', '4130', '4140', '4150', '4160'] THEN 'public'
            WHEN {{legalForm}} IN ['9220', '9230', '9260'] THEN 'associative'
            WHEN {{legalForm}} = '3205' THEN 'international'
            WHEN {{legalForm}} IN ['5415', '5515', '5615'] THEN 'mixed'
        END
        """;

    private const string MissingCurrentLegalRegistration = """
        NOT all(organizationId IN attestedOrganizations WHERE
            (legal.projectedOrganizations IS NULL OR organizationId IN legal.projectedOrganizations)
            AND EXISTS {
                MATCH (:Organization {id: organizationId})-[:REGISTERED_AS {siren: legal.siren}]
                    ->(:SourceDocument {id: legal.currentDocumentId})
            })
        """;

    private static string IdentifierDocumentKey(string document) => $$"""
        CASE
            WHEN toLower({{document}}.id) STARTS WITH 'bodacc:'
            THEN 'bodacc:' + toUpper(split({{document}}.id, ':')[1])
            WHEN {{document}}.id STARTS WITH 'comptes-associations:'
            THEN 'comptes-associations:' + {{document}}.externalId
            WHEN {{document}}.id STARTS WITH 'banatic-commune:'
            THEN 'banatic-commune:' + {{document}}.externalId
            WHEN {{document}}.id STARTS WITH 'dgcl-communes:' OR {{document}}.id STARTS WITH 'insee-communes:'
            THEN split({{document}}.id, ':')[0] + ':' + {{document}}.externalId
        END
        """;

    private static string VisibleIdentifierDocument(string document) => $$"""
        NOT coalesce({{document}}.internalOnly, false)
        AND NOT EXISTS { MATCH (:Withdrawal {id: {{document}}.id}) }
        AND NOT EXISTS {
            WITH {{IdentifierDocumentKey(document)}} AS stableKey
            WHERE stableKey IS NOT NULL
            MATCH (identifierWithdrawal:Withdrawal)
            WHERE identifierWithdrawal.id = stableKey
                OR identifierWithdrawal.id STARTS WITH (stableKey + ':')
                OR (stableKey STARTS WITH 'comptes-associations:' AND EXISTS {
                    MATCH (previous:SourceDocument {id: identifierWithdrawal.id, externalId: {{document}}.externalId})
                    WHERE previous.id STARTS WITH 'comptes-associations:'
                })
        }
        """;

    private static string BiographyOrganizationProofVisibility(string record, string recordProof, string document) => $$"""
        NOT EXISTS { MATCH (:Withdrawal {id: {{record}}.id}) }
        AND NOT EXISTS { MATCH (:Withdrawal {id: {{document}}.id}) }
        AND NOT EXISTS { MATCH (:Withdrawal {id: {{recordProof}}.attestedSiren}) }
        AND COUNT {
            MATCH ({{record}})-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: {{recordProof}}.positionId}]->(evidence:SourceDocument)
            WHERE identifier.nature IN ['official-act', 'administrative'] AND trim(identifier.locator) <> ''
                AND {{VisibleIdentifierDocument("evidence")}}
            RETURN DISTINCT identifier.nature
        } = 2
        """;

    private static string MunicipalOrganizationProofVisibility => $$"""
        NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
        AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
        AND NOT EXISTS { MATCH (:Withdrawal {id: recordProof.attestedSiren}) }
        AND EXISTS {
            MATCH (check:SyncCheck {source: '{{HatvpMunicipalRegistryConnector.Source}}:' + recordProof.positionId,
                documentId: document.id, municipalityCode: record.municipalityCode, siren: recordProof.attestedSiren,
                checkedAt: recordProof.municipalCheckedAt, status: 'corroborated'})
            MATCH (position:Position {id: recordProof.positionId, startDate: check.startsOn})-[:DECLARED_IN]->(declaration:Declaration)
            WHERE NOT EXISTS {
                MATCH (:Withdrawal {id: '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version})
            }
        }
        AND COUNT {
            MATCH (record)-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: recordProof.positionId}]->(evidence:SourceDocument)
            WHERE identifier.nature IN ['municipal-archive', 'municipal-geography', 'municipal-current']
                AND trim(identifier.locator) <> '' AND {{VisibleIdentifierDocument("evidence")}}
            RETURN DISTINCT identifier.nature
        } = 3
        """;

    private static string PublishedMunicipalRegistration => $$"""
        EXISTS {
            MATCH (municipalLegal:LegalIdentityState {siren: recordProof.attestedSiren})
                -[:AUTHORIZES_LEGAL_DOCUMENT]->(municipalRegistry:SourceDocument {connector: 'entreprises', imported: true})
                <-[:SUPPORTED_BY]-(municipalSnapshot:LegalIdentitySnapshot {siren: recordProof.attestedSiren,
                    legalForm: '7210', administrativeStatus: 'A'})
            MATCH (municipalPosition:Position {id: recordProof.positionId})
            WHERE municipalLegal.currentDocumentId = municipalRegistry.id
                AND NOT coalesce(municipalLegal.diffusionRestricted, false)
                AND organization.id IN coalesce(municipalLegal.projectedOrganizations, [])
                AND municipalSnapshot.createdAt <= municipalPosition.startDate
                AND {{VisibleLegalDocument("municipalRegistry")}}
                AND NOT EXISTS { MATCH (:Withdrawal {id: municipalRegistry.id}) }
        }
        """;

    private static string DocumentedSirenProof => OrganizationIdentifierProof(requireMunicipalRegistration: true);
    private static string DocumentedSirenCandidateProof => OrganizationIdentifierProof(requireMunicipalRegistration: false);

    private static string OrganizationIdentifierProof(bool requireMunicipalRegistration) => $$"""
        {{VisibleOrganization}} AND {{VisibleRecordProof}}
        AND (coalesce(document.connector, '') <> 'decp' OR document.decpIdentifiersValidated = true)
        AND (recordProof.attestedSiren IS NULL OR CASE
            WHEN document.connector = 'hatvp' AND record.municipalityCode IS NOT NULL
                THEN {{MunicipalOrganizationProofVisibility}}
                    {{(requireMunicipalRegistration ? "AND " + PublishedMunicipalRegistration : "")}}
            ELSE (coalesce(document.connector, '') <> 'hatvp' OR EXISTS {
                MATCH (:SyncCheck {source: '{{HatvpBodaccSource}}:' + recordProof.positionId,
                    siren: recordProof.attestedSiren, checkedAt: recordProof.bodaccCheckedAt})
            }) AND ({{BiographyOrganizationProofVisibility("record", "recordProof", "document")}})
        END)
        """;

    private static string BiographyIdentifierEvidenceFrom(string record, string recordProof) => $$"""
        COLLECT {
            MATCH ({{record}})-[identifier:IDENTIFIER_SUPPORTED_BY {positionId: {{recordProof}}.positionId}]->(evidence:SourceDocument)
            WHERE {{VisibleIdentifierDocument("evidence")}}
            RETURN evidence {.*, locator: identifier.locator, nature: identifier.nature,
                collectedAt: coalesce(identifier.checkedAt, evidence.collectedAt),
                recordUrl: identifier.recordUrl, publicReference: false} AS identifierSource
            ORDER BY identifierSource.nature, identifierSource.id
        }
        """;

    private static string BiographyIdentifierEvidence => BiographyIdentifierEvidenceFrom("record", "recordProof");

    private static string BiographyLegalIdentity => $$"""
        MATCH (organization)-[identity:REGISTERED_AS {siren: recordProof.attestedSiren}]->
            (registry:SourceDocument {connector: 'entreprises', imported: true})
        MATCH (legal:LegalIdentityState {siren: identity.siren, currentDocumentId: registry.id})
            -[:AUTHORIZES_LEGAL_DOCUMENT]->(registry)
        WHERE registry.externalId = identity.siren AND trim(identity.locator) <> ''
            AND NOT coalesce(legal.diffusionRestricted, false) AND {{VisibleLegalDocument("registry")}}
            AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
            AND EXISTS {
                MATCH (noticeSource:SourceState {id: document.connector})
                WHERE NOT coalesce(noticeSource.internalOnly, false)
                    AND document.id IN coalesce(noticeSource.currentDocumentIds, [noticeSource.currentDocumentId])
            }
            AND {{DocumentedSirenProof}}
        RETURN identity {.*, organizationSector: CASE
            WHEN legal.projectedOrganizations IS NULL OR organization.id IN legal.projectedOrganizations
            THEN {{RegisteredOrganizationSector("identity.legalForm")}} END,
            sources: [registry {.*, locator: identity.locator, nature: 'legal-register'},
            {{OrganizationEvidence}}] + {{BiographyIdentifierEvidence}}} AS entry
        """;

    private static string DocumentaryEmployerLegalIdentity(bool forRole = false) => $$"""
        WITH *, organization AS candidateOrganization WHERE organization.id STARTS WITH 'hatvp:org:'
            AND EXISTS {
                MATCH (organization)-[:REGISTERED_AS]->(:SourceDocument {connector: 'entreprises', imported: true})
            }
        CALL (candidateOrganization) {
            {{DocumentaryEmployerMatches(uniqueRole: forRole, scoped: true)}}
            RETURN candidateDocument, candidatePosition, candidateProof, corroboration
        }
        WITH * {{(forRole ? "WHERE candidateDocument = document AND candidatePosition = position" : "")}}
        ORDER BY candidatePosition.id, corroboration.observedOn
        WITH organization, collect(DISTINCT corroboration.siren) AS units,
            head(collect({document: candidateDocument, declaration: candidateProof, evidence: corroboration})) AS chosen
        WHERE size(units) = 1
        WITH organization, chosen, head(units) AS documentarySiren, chosen.document AS declaredDocument
        {{ProjectedDocumentaryEmployer("organization", "documentarySiren")}}
        RETURN {{DocumentaryEmployerIdentity("declaredDocument", "chosen.declaration", "chosen.evidence")}} AS entry
        """;

    private static string DocumentaryEmployerIdentity(string document, string proof, string corroboration) => $$"""
        identity {.*, organizationSector: {{RegisteredOrganizationSector("identity.legalForm")}},
            corroboratedOn: {{corroboration}}.observedOn,
            sources: [registry {.*, locator: identity.locator, nature: 'legal-register'},
                {{document}} {.*, externalId: {{proof}}.externalId, version: {{proof}}.version,
                    filedAt: {{proof}}.filedAt, locator: {{proof}}.locator, nature: {{proof}}.nature}]
                + {{corroboration}}.sources}
        """;

    private static string DocumentedOrganizationIdentity => $$"""
        CALL (organization, record, document) {
            CALL (organization) {
                {{CurrentOrganizationIdentifierRecords}}
                RETURN collect(DISTINCT {{AttestedOrganizationSiren}}) AS sirens, count(record.siret) AS establishments
            }
            WITH * WHERE size(sirens) < 2 AND establishments = 0 AND EXISTS {
                MATCH (provider:SourceState {id: 'entreprises'})
                WHERE NOT coalesce(provider.internalOnly, false)
            }
            CALL (organization, record, document) {
                MATCH (record)-[recordProof:SUPPORTED_BY]->(document)
                WHERE recordProof.attestedSiren IS NOT NULL
                {{BiographyLegalIdentity}}
                UNION ALL
                {{DocumentaryEmployerLegalIdentity()}}
            }
            WITH entry, sirens
            ORDER BY entry.siren, entry.sources[1].locator
            WITH head(collect(sirens)) AS attestedSirens, count(DISTINCT entry.siren) AS units, head(collect(entry)) AS identity
            RETURN CASE WHEN units = 1 AND (size(attestedSirens) = 0 OR attestedSirens = [identity.siren])
                THEN identity END AS documentedIdentity
        }
        """;

    private static string ProjectedDocumentaryEmployer(string organization, string siren) => $$"""
        MATCH ({{organization}})-[identity:REGISTERED_AS {siren: {{siren}}}]->(registry:SourceDocument {connector: 'entreprises', imported: true})
        MATCH (legal:LegalIdentityState {siren: {{siren}}, currentDocumentId: registry.id})-[:AUTHORIZES_LEGAL_DOCUMENT]->(registry)
        WHERE registry.externalId = {{siren}} AND trim(identity.locator) <> ''
            AND (legal.projectedOrganizations IS NULL OR {{organization}}.id IN legal.projectedOrganizations)
            AND NOT coalesce(legal.diffusionRestricted, false) AND {{VisibleLegalDocument("registry")}}
            AND NOT EXISTS { MATCH (:Withdrawal {id: registry.id}) }
            AND NOT EXISTS { MATCH (:Withdrawal {id: {{siren}}}) }
        """;

    private static string DocumentedSiren => $$"""
        CALL (siren) {
            {{ActiveSnapshot}}
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {siren: siren})-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{DocumentedSirenCandidateProof}}
            RETURN organization
            UNION
            MATCH (state:SourceState)
            WHERE state.id IN ['{{BiographyConnector.Source}}', '{{EcologieBiographyConnector.Source}}', '{{HatvpConnector.Source}}']
                AND NOT coalesce(state.internalOnly, false)
            UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS noticeId
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)
                -[recordProof:SUPPORTED_BY {attestedSiren: siren}]->(document:SourceDocument {id: noticeId})
            WHERE document.connector = state.id AND NOT coalesce(document.internalOnly, false) AND {{DocumentedSirenCandidateProof}}
            RETURN organization
            UNION
            {{DocumentaryEmployerMatches()}}
            WHERE corroboration.siren = siren
            RETURN candidateOrganization AS organization
        }
        """;

    public async Task<bool> HasDocumentedSirenAsync(string siren, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            "WITH $siren AS siren\n" + DocumentedSiren + "\nRETURN organization.id LIMIT 1",
            new { siren }, write: false, token);
        return rows.Count > 0;
    }

    private static string LockedEntrepriseCheck => $$"""
        MATCH (importState:SourceState {id: $source})
        SET importState.lockVersion = coalesce(importState.lockVersion, 0) + 1
        WITH importState WHERE importState.owner = $runId AND importState.leaseUntil >= datetime()
        MATCH (run:ImportRun {id: $runId, source: $source})
        CALL () {
            WITH $siren AS siren
            {{DocumentedSiren}}
            WITH DISTINCT organization.id AS id ORDER BY id
            RETURN collect(id) AS attestedOrganizations
        }
        """;

    public async Task RecordEntrepriseNoResultAsync(string runId, string siren, string now, CancellationToken token)
    {
        // An empty search does not revoke a previously published legal identity.
        var rows = await ExecuteAsync(
            $$"""
            {{LockedEntrepriseCheck}}
            WITH importState, run, attestedOrganizations WHERE size(attestedOrganizations) > 0
            MERGE (check:SyncCheck {source: $source + ':' + $siren})
            SET check.status = $outcome, check.checkedAt = $now, check.attestedOrganizations = attestedOrganizations,
                importState.owner = null, importState.leaseUntil = null,
                run.status = $outcome, run.lookupOutcome = $outcome, run.finishedAt = $now, run.siren = $siren,
                run.received = 0, run.valid = 0, run.rejected = 0, run.unresolved = 1, run.duplicates = 0
            RETURN run.id
            """,
            new { source = EntrepriseConnector.Source, runId, siren, now, outcome = EntrepriseObservation.NoResult },
            write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("Le contrôle d’identité juridique requiert le verrou d’import et une preuve SIREN publiée.");
        }
    }

    public async Task<bool> AcceptEntrepriseSnapshotAsync(
        string runId, EntrepriseObservation entry, string now, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var document = entry.Document ?? throw new ArgumentException("Une photographie d’identité juridique est requise.", nameof(entry));
        var company = entry.Company;
        var rows = await ExecuteAsync(
            $$"""
            {{LockedEntrepriseCheck}}
            WITH importState, run, $siren AS siren, attestedOrganizations
            WHERE size(attestedOrganizations) > 0 OR $restricted
            MERGE (legal:LegalIdentityState {siren: siren})
            SET legal.lockVersion = coalesce(legal.lockVersion, 0) + 1
            WITH importState, run, legal, attestedOrganizations
            OPTIONAL MATCH (unattested:ProcessedMessage {id: legal.acceptedEventId, outcome: 'unattested'})
            WITH importState, run, legal, attestedOrganizations,
                coalesce(legal.acceptedDocumentId = $documentId AND legal.acceptedOrganizations = attestedOrganizations
                    AND (unattested IS NULL OR legal.acceptedSequence = legal.projectedSequence)
                    AND ($restricted OR coalesce(legal.projectedSequence, 0) <> legal.acceptedSequence
                        OR NOT ({{MissingCurrentLegalRegistration}})), false) AS unchanged
            MERGE (document:SourceDocument {id: $documentId})
            ON CREATE SET document += $properties, document.connector = $source
            MERGE (document)<-[:SUPPORTED_BY]-(snapshot:LegalIdentitySnapshot)
            ON CREATE SET snapshot += $metadata
            WITH importState, run, legal, document, snapshot, attestedOrganizations, unchanged,
                coalesce(legal.acceptedSequence, 0) + 1 AS sequence,
                CASE WHEN legal.acceptedSequence IS NULL THEN 'bootstrap' ELSE 'live' END AS mode
            FOREACH (_ IN CASE WHEN unchanged THEN [] ELSE [1] END |
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'LegalIdentity', aggregateId: legal.siren, aggregateSequence: sequence,
                    source: $source, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: $observedAt, recordedAt: $now, diffusionRestricted: $restricted,
                    idempotencyKey: $source + ':' + legal.siren + ':' + toString(sequence),
                    partitionKey: $source + ':' + legal.siren, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: mode, records: 1
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (event)-[:VALIDATES]->(snapshot)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
                SET legal.acceptedSequence = sequence, legal.acceptedEventId = event.id,
                    legal.acceptedDocumentId = document.id, legal.acceptedOrganizations = attestedOrganizations,
                    importState.lastAcceptedAt = $now
            )
            // Withdraw at acceptance, even while the projector is offline.
            FOREACH (_ IN CASE WHEN $restricted AND NOT unchanged THEN [1] ELSE [] END |
                SET legal.diffusionRestricted = true, legal.restrictedSequence = sequence
            )
            FOREACH (_ IN CASE WHEN unchanged AND legal.acceptedSequence = legal.projectedSequence THEN [1] ELSE [] END |
                SET importState.lastSuccessfulAt = $now
            )
            MERGE (check:SyncCheck {source: $source + ':' + $siren})
            SET legal.lastObservedAt = $observedAt,
                check.status = $outcome, check.checkedAt = $observedAt, check.attestedOrganizations = null,
                importState.owner = null, importState.leaseUntil = null,
                run.finishedAt = $now, run.lookupOutcome = $outcome,
                run.status = CASE WHEN unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.received = 1, run.valid = 1,
                run.rejected = 0, run.unresolved = 0, run.duplicates = 0
            MERGE (run)-[:USED]->(document)
            RETURN unchanged
            """,
            new
            {
                source = EntrepriseConnector.Source, runId, eventId, now, siren = entry.Siren,
                outcome = entry.Outcome, restricted = company is null,
                documentId = document.Id, properties = SourceDocumentProperties(document), observedAt = document.CollectedAt,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                metadata = new Dictionary<string, object?>
                {
                    ["siren"] = entry.Siren, ["name"] = company?.Denomination,
                    ["acronym"] = company?.Sigle, ["activityCode"] = company?.ActivitePrincipale,
                    ["legalForm"] = company?.NatureJuridique, ["administrativeStatus"] = company?.EtatAdministratif,
                    ["createdAt"] = company?.DateCreation?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["closedAt"] = company?.DateFermeture?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["headquartersSiret"] = company?.SiretSiege, ["locator"] = EntrepriseRecord.Locator
                }
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La validation de l’identité juridique requiert le verrou d’import et une preuve SIREN publiée.");
        }

        activity?.SetTag("source", EntrepriseConnector.Source);
        activity?.SetTag("event.id", eventId);
        activity?.SetTag("source.document.id", document.Id);
        return (bool)rows.Single()["unchanged"];
    }

    public async Task<string> ProjectEntrepriseSnapshotAsync(
        SourceSnapshotValidated message, string now, CancellationToken token, bool rebuild = false, TimeSpan? timeout = null)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (event:DomainEvent {id: $eventId, source: $source, eventType: 'SourceSnapshotValidated',
                schemaVersion: 1, aggregateType: 'LegalIdentity', aggregateSequence: $sequence})
                -[:BASED_ON]->(registry:SourceDocument {id: $documentId, connector: $source})
            MATCH (event)-[:VALIDATES]->(snapshot:LegalIdentitySnapshot {siren: event.aggregateId})-[:SUPPORTED_BY]->(registry)
            WHERE event.sourceDocumentId = registry.id
            MATCH (importState:SourceState {id: $source}), (run:ImportRun {id: event.importRunId, source: $source})
            MATCH (legal:LegalIdentityState {siren: snapshot.siren})
            SET importState.lockVersion = coalesce(importState.lockVersion, 0) + 1
            SET legal.lockVersion = coalesce(legal.lockVersion, 0) + 1
            WITH importState, event, registry, snapshot, legal, run
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH importState, event, registry, snapshot, legal, run,
                CASE WHEN NOT $rebuild AND processed IS NOT NULL THEN 'duplicate'
                    WHEN legal.acceptedEventId <> event.id THEN 'superseded'
                    WHEN $rebuild THEN 'rebuilt'
                    WHEN coalesce(legal.projectedSequence, 0) >= event.aggregateSequence THEN 'superseded'
                    ELSE 'projected' END AS outcome
            CALL (event, registry, snapshot, outcome) {
                WITH event, registry, snapshot, outcome, snapshot.siren AS siren
                WHERE outcome IN ['projected', 'rebuilt'] AND NOT coalesce(event.diffusionRestricted, false)
                {{DocumentedSiren}}
                WITH DISTINCT organization, event, registry, snapshot
                MERGE (organization)-[identity:REGISTERED_AS]->(registry)
                SET identity = properties(snapshot), identity.lastObservedAt = event.observedAt
                WITH organization.id AS organizationId ORDER BY organizationId
                RETURN collect(organizationId) AS attachedOrganizations
            }
            WITH importState, event, registry, legal, run, attachedOrganizations,
                CASE WHEN outcome IN ['projected', 'rebuilt'] AND NOT coalesce(event.diffusionRestricted, false)
                    AND size(attachedOrganizations) = 0 THEN 'unattested' ELSE outcome END AS outcome
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET legal.projectedSequence = event.aggregateSequence, importState.lastSuccessfulAt = $now,
                    legal.projectedOrganizations = attachedOrganizations, run.projectedAt = $now, run.status = 'succeeded'
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] AND event.diffusionRestricted THEN [1] ELSE [] END |
                REMOVE legal.currentDocumentId
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] AND NOT coalesce(event.diffusionRestricted, false) THEN [1] ELSE [] END |
                SET legal.currentDocumentId = registry.id, legal.diffusionRestricted = false, registry.imported = true
                MERGE (legal)-[authorization:AUTHORIZES_LEGAL_DOCUMENT]->(registry)
                SET authorization.sequence = event.aggregateSequence
            )
            FOREACH (_ IN CASE WHEN NOT $rebuild AND outcome IN ['superseded', 'unattested'] THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome <> 'rebuilt') THEN [] ELSE [1] END |
                MERGE (processed:ProcessedMessage {id: event.id})
                ON CREATE SET processed.projection = $source, processed.processedAt = $now, processed.outcome = outcome
            )
            RETURN outcome
            """,
            new
            {
                eventId = message.EventId.ToString("D"), source = message.Source, documentId = message.SourceDocumentId,
                sequence = message.AggregateSequence, now, rebuild
            }, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le message d’identité juridique ne correspond à aucun événement validé.");
    }

    public async Task<bool> RebuildEntrepriseProjectionAsync(string siren, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (legal:LegalIdentityState {siren: $siren})
            MATCH (event:DomainEvent {id: legal.acceptedEventId})
            RETURN event.id AS id, event.sourceDocumentId AS documentId, event.aggregateSequence AS sequence
            """, new { siren }, write: false, token);
        var row = rows.SingleOrDefault();
        return row is not null && await ProjectEntrepriseSnapshotAsync(
            new SourceSnapshotValidated(Guid.ParseExact((string)row["id"], "D"), EntrepriseConnector.Source,
                (string)row["documentId"], (long)row["sequence"]), now, token, rebuild: true) == "rebuilt";
    }
}
