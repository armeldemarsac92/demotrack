using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Events;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record DecpCounts(long Contracts, long Versions, long Occurrences);
internal sealed record DecpPublication(string Id, string? PublishedAt, bool IdentifiersValidated, string? Url,
    string? ResourceId, string? CatalogSha1);

internal sealed partial class GraphStore
{
    private const string ProcurementOrganizationOccurrences = """
        CALL (organization, document) {
            MATCH (organization)-[:AWARDED]->(contract:PublicContract)-[:HAS_VERSION]->(version:PublicContractVersion)
                -[occurrence:SUPPORTED_BY]->(document)
            RETURN contract, version, null AS modificationId, occurrence.locator + '.acheteur.id' AS occurrenceLocator
            UNION ALL
            MATCH (organization)<-[party:AWARDED_TO]-(version:PublicContractVersion)
                -[occurrence:SUPPORTED_BY]->(document)
            MATCH (contract:PublicContract)-[:HAS_VERSION]->(version)
            RETURN contract, version, null AS modificationId, occurrence.locator + party.locator AS occurrenceLocator
            UNION ALL
            MATCH (organization)<-[party:AWARDED_TO]-(modification:PublicContractModification)
                <-[:HAS_MODIFICATION]-(version:PublicContractVersion)-[occurrence:SUPPORTED_BY]->(document)
            MATCH (contract:PublicContract)-[:HAS_VERSION]->(version)
            RETURN contract, version, modification.id AS modificationId, occurrence.locator + party.locator AS occurrenceLocator
        }
        WITH contract, version, modificationId, occurrenceLocator, document
        WHERE occurrenceLocator IS NOT NULL AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
            AND none(id IN [contract.id, version.id, modificationId] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    private const string VisibleProcurementOrganizationProof = $$"""
        EXISTS { {{ProcurementOrganizationOccurrences}} }
        """;

    private const string ProcurementOrganizationLocator = $$"""
        head(COLLECT {
            {{ProcurementOrganizationOccurrences}}
            RETURN occurrenceLocator ORDER BY occurrenceLocator LIMIT 1
        })
        """;

    public Task WriteDecpDocumentAsync(string runId, SourceDocument document, CancellationToken token) =>
        WriteDocumentAsync(DecpConnector.Source, runId, document, token);

    public async Task<DecpPublication?> GetLatestDecpPublicationAsync(string filename, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'decp'})
            OPTIONAL MATCH (month:DecpMonth {filename: $filename})
            WITH state, month
            UNWIND CASE WHEN month IS NOT NULL THEN [month.acceptedDocumentId]
                ELSE coalesce(state.currentDocumentIds, [state.currentDocumentId]) END AS priorId
            MATCH (document:SourceDocument {id: priorId, filename: $filename, connector: 'decp'})
            WHERE month IS NOT NULL OR document.imported = true
            RETURN DISTINCT document.id AS id, document.publishedAt AS publishedAt, document.url AS url,
                month IS NOT NULL OR coalesce(document.decpIdentifiersValidated, false) AS identifiersValidated,
                document.externalId AS resourceId,
                CASE WHEN month IS NOT NULL THEN document.decpCatalogSha1 END AS catalogSha1
            """, new { filename }, write: false, token);
        var row = rows.SingleOrDefault();
        return row is null ? null : new DecpPublication((string)row["id"], (string?)row["publishedAt"],
            (bool)row["identifiersValidated"], (string?)row["url"], (string?)row["resourceId"],
            (string?)row["catalogSha1"]);
    }

    public Task WriteDecpAsync(string runId, string documentId, IReadOnlyList<DecpRecord> records, CancellationToken token) =>
        WriteOwnedAsync(runId, documentId,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            CALL (document, row) {
                UNWIND [row.buyer] + row.suppliers +
                    reduce(suppliers = [], modification IN row.modifications | suppliers + modification.suppliers) AS party
                MERGE (organization:Organization {id: party.organizationId})
                SET organization.decpSiren = party.siren, organization.decpIdentifierValidated = party.siren IS NOT NULL,
                    organization.decpIdentifierType = party.identifierType,
                    organization.decpDeclaredIdentifier = party.identifier
                MERGE (record:OrganizationRecord {id: party.organizationId + ':' + document.id})
                ON CREATE SET record.organizationId = organization.id, record.documentId = document.id,
                    record.externalId = party.identifier, record.searchName = party.identifier
                SET record.siren = party.siren, record.siret = party.siret,
                    record.type = CASE WHEN party.siren IS NOT NULL THEN 'Identifiant juridique publié'
                        WHEN party.identifierType IN ['SIREN', 'SIRET'] THEN 'Identifiant déclaré DECP (clé invalide)'
                        ELSE 'Identifiant déclaré DECP' END
                MERGE (organization)-[:DESCRIBED_BY]->(record)
                MERGE (record)-[proof:SUPPORTED_BY]->(document)
                ON CREATE SET proof.locator = row.locator + party.locator, proof.nature = 'procurement-identifier'
            }
            MATCH (buyer:Organization {id: row.buyer.organizationId})
            MERGE (contract:PublicContract {id: row.contractId})
            ON CREATE SET contract.marketId = row.marketId, contract.buyerSiret = row.buyer.identifier
            MERGE (buyer)-[:AWARDED]->(contract)
            MERGE (version:PublicContractVersion {id: row.versionId})
            ON CREATE SET version += row.properties
            MERGE (contract)-[:HAS_VERSION]->(version)
            MERGE (version)-[:SUPPORTED_BY {locator: row.locator}]->(document)
            WITH version, row
            CALL (version, row) {
                UNWIND row.suppliers AS party
                MATCH (supplier:Organization {id: party.organizationId})
                MERGE (version)-[:AWARDED_TO {locator: party.locator}]->(supplier)
            }
            CALL (version, row) {
                UNWIND row.modifications AS entry
                MERGE (modification:PublicContractModification {id: version.id + ':' + entry.locator})
                ON CREATE SET modification += entry.properties, modification.locator = entry.locator
                MERGE (version)-[:HAS_MODIFICATION]->(modification)
                WITH modification, entry
                CALL (modification, entry) {
                    UNWIND entry.suppliers AS party
                    MATCH (supplier:Organization {id: party.organizationId})
                    MERGE (modification)-[:AWARDED_TO {locator: party.locator}]->(supplier)
                }
            }
            """, new Dictionary<string, object?> { ["rows"] = records.Select(DecpRow).ToArray() }, token, DecpConnector.Source);

    public async Task<DecpCounts> CountDecpAsync(string documentId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {id: $documentId})<-[proof:SUPPORTED_BY]-(version:PublicContractVersion)
                <-[:HAS_VERSION]-(contract:PublicContract)
            RETURN count(DISTINCT contract) AS contracts, count(DISTINCT version) AS versions, count(proof) AS occurrences
            """, new { documentId }, write: false, token);
        var row = rows.Single();
        return new DecpCounts((long)row["contracts"], (long)row["versions"], (long)row["occurrences"]);
    }

    public async Task<long> CountMissingDecpContractsAsync(string priorId, string documentId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (prior:SourceDocument {id: $priorId})<-[:SUPPORTED_BY]-(:PublicContractVersion)
                <-[:HAS_VERSION]-(contract:PublicContract)
            WITH DISTINCT contract
            MATCH (candidate:SourceDocument {id: $documentId})
            WHERE NOT EXISTS {
                MATCH (contract)-[:HAS_VERSION]->(:PublicContractVersion)-[:SUPPORTED_BY]->(candidate)
            }
            RETURN count(contract) AS missing
            """, new { priorId, documentId }, write: false, token);
        return (long)rows.Single()["missing"];
    }

    public async Task AcceptDecpSnapshotAsync(string runId, SourceDocument? sourceDocument, DecpPublication? prior,
        bool unchanged, string? catalogSha1, string now, DecpCounts counts, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.reconcile");
        var eventId = Guid.ParseExact(runId, "N").ToString("D");
        var documentId = sourceDocument?.Id ?? prior!.Id;
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'decp'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId, source: state.id}),
                (document:SourceDocument {id: $documentId, connector: state.id})
            SET document.decpCatalogSha1 = coalesce($catalogSha1, document.decpCatalogSha1)
            WITH state, run, document, coalesce(state.acceptedSequence, 0) + 1 AS sequence
            FOREACH (_ IN CASE WHEN $unchanged THEN [] ELSE [1] END |
                MERGE (month:DecpMonth {filename: document.filename})
                ON CREATE SET month.projectedSequence = 0
                SET month.acceptedDocumentId = document.id, month.acceptedSequence = sequence,
                    state.acceptedSequence = sequence,
                    document.publishedAt = $publishedAt
                CREATE (event:DomainEvent {
                    id: $eventId, eventType: 'SourceSnapshotValidated', schemaVersion: 1,
                    aggregateType: 'Source', aggregateId: state.id, aggregateSequence: sequence,
                    source: state.id, sourceDocumentId: document.id, importRunId: run.id,
                    observedAt: $observedAt, recordedAt: $now, sourcePublishedAt: $publishedAt,
                    idempotencyKey: state.id + ':' + toString(sequence), partitionKey: state.id, correlationId: run.id,
                    producerVersion: '1', derivationRuleVersion: '1', reconciliationMode: $mode,
                    records: $versions, contracts: $contracts
                })
                SET event.traceParent = $traceParent, event.traceState = $traceState
                CREATE (event)-[:BASED_ON]->(document)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0,
                    availableAt: datetime(), createdAt: datetime()})
            )
            SET state.owner = null, state.leaseUntil = null,
                run.finishedAt = $now, run.status = CASE WHEN $unchanged THEN 'unchanged' ELSE 'accepted' END,
                run.publishedAt = $publishedAt, run.received = $occurrences, run.valid = $versions,
                run.duplicates = $occurrences - $versions, run.contracts = $contracts
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """, new
            {
                runId, eventId, documentId, now, unchanged, catalogSha1,
                publishedAt = prior?.Id == documentId ? prior.PublishedAt : sourceDocument?.PublishedAt,
                mode = prior is null ? "bootstrap" : "live",
                observedAt = sourceDocument?.CollectedAt,
                traceParent = Activity.Current?.Id, traceState = Activity.Current?.TraceStateString,
                contracts = counts.Contracts, versions = counts.Versions, occurrences = counts.Occurrences
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La validation DECP a perdu son verrou.");
        }
        activity?.SetTag("source", DecpConnector.Source);
        activity?.SetTag("event.id", unchanged ? null : eventId);
        activity?.SetTag("source.document.id", documentId);
    }

    public async Task<string> ProjectDecpSnapshotAsync(SourceSnapshotValidated snapshot, string now, CancellationToken token,
        bool rebuild = false, TimeSpan? timeout = null)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (event:DomainEvent {id: $eventId, source: 'decp', eventType: 'SourceSnapshotValidated', schemaVersion: 1})
                -[:BASED_ON]->(document:SourceDocument {id: $documentId, connector: 'decp'})
            WHERE event.sourceDocumentId = document.id AND event.aggregateSequence = $sequence AND $source = event.source
            MATCH (state:SourceState {id: 'decp'}), (run:ImportRun {id: event.importRunId, source: 'decp'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH event, document, run, state
            MATCH (month:DecpMonth {filename: document.filename})
            OPTIONAL MATCH (processed:ProcessedMessage {id: event.id})
            WITH event, document, run, state, month,
                CASE WHEN $rebuild AND month.acceptedSequence = event.aggregateSequence
                    AND month.acceptedDocumentId = document.id THEN 'rebuilt'
                    WHEN processed IS NOT NULL THEN 'duplicate'
                    WHEN month.acceptedSequence <> event.aggregateSequence OR month.acceptedDocumentId <> document.id
                        OR month.projectedSequence >= event.aggregateSequence THEN 'superseded'
                    ELSE 'projected' END AS outcome
            WITH event, document, run, state, month, outcome, COLLECT {
                UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
                MATCH (prior:SourceDocument {id: priorId})
                WHERE prior.filename <> document.filename
                RETURN prior.id
            } AS otherMonths
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                SET state.currentDocumentIds = CASE
                        WHEN document.id IN coalesce(state.currentDocumentIds, []) THEN state.currentDocumentIds
                        ELSE otherMonths + [document.id] END,
                    state.lastSuccessfulAt = CASE
                        WHEN event.migrationVersion IS NULL THEN $now
                        WHEN state.lastSuccessfulAt IS NULL OR state.lastSuccessfulAt < run.finishedAt THEN run.finishedAt
                        ELSE state.lastSuccessfulAt END,
                    month.projectedSequence = event.aggregateSequence, document.imported = true,
                    document.decpIdentifiersValidated = true, run.status = 'succeeded', run.projectedAt = $now
            )
            // Keep the source-wide summary in acceptance order.
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] AND event.migrationVersion IS NULL AND
                coalesce(state.projectedSequence, 0) <= event.aggregateSequence THEN [1] ELSE [] END |
                SET state.projectedSequence = event.aggregateSequence, state.currentDocumentId = document.id,
                    state.publishedAt = event.sourcePublishedAt, state.records = event.records
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] AND event.legacySourceHead
                AND state.currentDocumentId IS NULL THEN [1] ELSE [] END |
                SET state.currentDocumentId = document.id,
                    state.publishedAt = event.sourcePublishedAt, state.records = event.records
            )
            FOREACH (_ IN CASE WHEN outcome = 'superseded' AND event.migrationVersion IS NULL THEN [1] ELSE [] END |
                SET run.status = 'superseded'
            )
            FOREACH (_ IN CASE WHEN outcome IN ['projected', 'rebuilt'] THEN [1] ELSE [] END |
                MERGE (schedule:SourceSchedule {id: 'entreprises'})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
                    schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            FOREACH (_ IN CASE WHEN outcome = 'duplicate' OR ($rebuild AND outcome = 'superseded') THEN [] ELSE [1] END |
                MERGE (receipt:ProcessedMessage {id: event.id})
                ON CREATE SET receipt.projection = 'decp', receipt.processedAt = $now, receipt.outcome = outcome
            )
            RETURN outcome
            """, new
            {
                eventId = snapshot.EventId.ToString("D"), source = snapshot.Source, documentId = snapshot.SourceDocumentId,
                sequence = snapshot.AggregateSequence, now, rebuild
            }, write: true, token, timeout);
        return rows.SingleOrDefault()?["outcome"] as string
            ?? throw new InvalidDataException("Le message DECP ne correspond à aucun événement validé.");
    }

    public Task<Dictionary<string, object?>[]> ContractsAsync(string organizationId, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            WHERE NOT coalesce(state.internalOnly, false) AND NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
            WITH collect(DISTINCT document) AS activeDocuments
            MATCH (organization:Organization {id: $organizationId})
            WHERE {{VisibleOrganization}} AND EXISTS {
                MATCH (organization)-[:DESCRIBED_BY]->(:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                WHERE document IN activeDocuments AND {{VisibleRecordProof}}
            }
            CALL (organization, activeDocuments) {
                RETURN organization AS actor
                UNION
                MATCH (organization)-[:DESCRIBED_BY]->(record:OrganizationRecord)-[recordProof:SUPPORTED_BY]->(document)
                WHERE document IN activeDocuments AND {{VisibleRecordProof}}
                    AND NOT coalesce(record.invalidSiret, false)
                    AND (document.connector <> 'decp' OR document.decpIdentifiersValidated = true)
                    AND NOT EXISTS { MATCH (:Withdrawal {id: record.id}) }
                OPTIONAL CALL (organization, record, document) {
                    WITH * WHERE record.siren IS NULL AND record.siret IS NULL
                    {{DocumentedOrganizationIdentity}}
                    RETURN documentedIdentity.siren AS documentarySiren
                }
                WITH collect(DISTINCT CASE WHEN record.siren IS NOT NULL THEN {siren: record.siren, siret: record.siret} END) AS identifiers,
                    collect(DISTINCT documentarySiren) AS corroborated
                UNWIND CASE WHEN size(identifiers) > 0 THEN identifiers WHEN size(corroborated) = 1
                    THEN [{siren: head(corroborated), siret: null}] ELSE [] END AS identifier
                WITH identifier.siren AS siren, identifier.siret AS siret
                MATCH (actor:Organization {decpSiren: siren, decpIdentifierValidated: true})
                WHERE (siret IS NULL OR actor.id = 'decp:organization:siret:' + siret)
                    AND NOT EXISTS { MATCH (:Withdrawal {id: actor.id}) }
                    AND NOT EXISTS { MATCH (:Withdrawal {id: siren}) }
                RETURN actor
            }
            CALL (actor) {
                MATCH (actor)-[:AWARDED]->(contract:PublicContract)-[:HAS_VERSION]->(version:PublicContractVersion)
                RETURN contract, version, 'buyer' AS role
                UNION
                MATCH (actor)<-[:AWARDED_TO]-(version:PublicContractVersion)<-[:HAS_VERSION]-(contract:PublicContract)
                RETURN contract, version, 'supplier' AS role
                UNION
                MATCH (actor)<-[:AWARDED_TO]-(modification:PublicContractModification)
                    <-[:HAS_MODIFICATION]-(version:PublicContractVersion)<-[:HAS_VERSION]-(contract:PublicContract)
                WHERE NOT EXISTS { MATCH (:Withdrawal {id: modification.id}) }
                RETURN contract, version, 'modificationSupplier' AS role
            }
            MATCH (buyer:Organization)-[:AWARDED]->(contract)
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: contract.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: version.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: buyer.id}) }
                AND EXISTS {
                    MATCH (version)-[:SUPPORTED_BY]->(document)
                    WHERE document IN activeDocuments
                }
            WITH activeDocuments, contract, version, buyer, collect(DISTINCT role) AS roles
            ORDER BY version.notificationDate IS NULL, version.notificationDate DESC, contract.id, version.id
            SKIP $skip LIMIT $limit
            WITH contract, version, buyer, roles, COLLECT {
                MATCH (version)-[proof:SUPPORTED_BY]->(document)
                WHERE document IN activeDocuments
                RETURN document {.*, locator: proof.locator, nature: 'procurement-record'} AS evidence
                ORDER BY document.id, proof.locator
            } AS sources
            RETURN version { .id, .provider, .nature, .object, .cpv, .procedure, .notificationDate, .publicationDate,
                .amount, .durationMonths, .dateConflict, contractId: contract.id, marketId: contract.marketId, roles: roles,
                buyer: {id: buyer.id, identifier: contract.buyerSiret, identifierType: 'SIRET',
                    sources: [source IN sources | source {.*, locator: source.locator + '.acheteur.id'}]},
                suppliers: COLLECT {
                    MATCH (version)-[award:AWARDED_TO]->(supplier)
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: supplier.id}) }
                    RETURN {{DecpSupplier}} AS entry
                    ORDER BY supplier.id, award.locator
                },
                modifications: COLLECT {
                    MATCH (version)-[:HAS_MODIFICATION]->(modification:PublicContractModification)
                    WHERE NOT EXISTS { MATCH (:Withdrawal {id: modification.id}) }
                    RETURN modification { .id, .number, .notificationDate, .publicationDate, .amount, .durationMonths,
                        .dateConflict,
                        sources: [source IN sources | source {.*, locator: source.locator + modification.locator}],
                        suppliers: COLLECT {
                            MATCH (modification)-[award:AWARDED_TO]->(supplier)
                            WHERE NOT EXISTS { MATCH (:Withdrawal {id: supplier.id}) }
                            RETURN {{DecpSupplier}} AS entry
                            ORDER BY supplier.id, award.locator
                        }
                    } AS change ORDER BY modification.number, modification.locator
                }, sources: sources
            } AS data
            ORDER BY data.notificationDate IS NULL, data.notificationDate DESC, data.contractId, data.id
            """, new { organizationId, skip, limit }, token);

    private const string DecpSupplier =
        "supplier {.id, identifier: coalesce(supplier.decpDeclaredIdentifier, split(supplier.id, ':')[-1]), " +
        "identifierType: coalesce(supplier.decpIdentifierType, toUpper(split(supplier.id, ':')[-2])), " +
        "sources: [source IN sources | source {.*, locator: source.locator + award.locator}]}";

    private static Dictionary<string, object?> DecpRow(DecpRecord record)
    {
        var marketHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(record.MarketId)));
        var contractId = $"decp:contract:{record.BuyerSiret}:{marketHash}";
        var properties = DecpTerms(record.DateNotification, record.DatePublication, record.Montant, record.DureeMois);
        properties["provider"] = record.Provider;
        properties["nature"] = record.Nature;
        properties["object"] = record.Objet;
        properties["cpv"] = record.CodeCpv;
        properties["procedure"] = record.Procedure;

        return new Dictionary<string, object?>
        {
            ["contractId"] = contractId, ["marketId"] = record.MarketId, ["locator"] = record.Locator,
            ["versionId"] = contractId + ":" + record.VersionHash, ["properties"] = properties,
            ["buyer"] = DecpParty("SIRET", record.BuyerSiret, record.BuyerIdentifierValid, ".acheteur.id"),
            ["suppliers"] = record.Titulaires.Select(holder =>
                DecpParty(holder.TypeIdentifiant, holder.Id, holder.IdentifierValid,
                    holder.Locator[record.Locator.Length..])).ToArray(),
            ["modifications"] = record.Modifications.Select(entry => DecpChange(record.Locator, entry)).ToArray()
        };
    }

    private static Dictionary<string, object?> DecpChange(string marketLocator, DecpModification modification)
    {
        var properties = DecpTerms(modification.DateNotification, modification.DatePublication, modification.Montant,
            modification.DureeMois);
        properties["number"] = modification.Id;
        return new Dictionary<string, object?>
        {
            ["locator"] = modification.Locator[marketLocator.Length..], ["properties"] = properties,
            ["suppliers"] = modification.Titulaires.Select(holder =>
                DecpParty(holder.TypeIdentifiant, holder.Id, holder.IdentifierValid,
                    holder.Locator[marketLocator.Length..])).ToArray()
        };
    }

    private static Dictionary<string, object?> DecpParty(string type, string identifier, bool identifierValid, string locator) => new()
    {
        ["organizationId"] = $"decp:organization:{type.ToLowerInvariant()}:{identifier}",
        ["identifier"] = identifier, ["identifierType"] = type,
        ["siren"] = identifierValid && type is "SIREN" or "SIRET" ? identifier[..9] : null,
        ["siret"] = identifierValid && type == "SIRET" ? identifier : null,
        ["locator"] = locator
    };

    private static Dictionary<string, object?> DecpTerms(DateOnly? notification, DateOnly? publication, decimal? amount,
        int? duration) => new()
    {
        ["notificationDate"] = DateText(notification), ["publicationDate"] = DateText(publication),
        ["amount"] = amount?.ToString(CultureInfo.InvariantCulture), ["durationMonths"] = duration,
        ["dateConflict"] = notification > publication
    };
}
