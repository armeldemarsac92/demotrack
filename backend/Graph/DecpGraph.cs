using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record DecpCounts(long Contracts, long Versions, long Occurrences);
internal sealed record DecpPublication(string Id, string? PublishedAt, bool IdentifiersValidated, string? Url);

internal sealed partial class GraphStore
{
    public Task WriteDecpDocumentAsync(string runId, SourceDocument document, CancellationToken token) =>
        WriteDocumentAsync(DecpConnector.Source, runId, document, token);

    public async Task<DecpPublication?> GetCurrentDecpPublicationAsync(string filename, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'decp'})
            UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
            MATCH (document:SourceDocument {id: priorId, filename: $filename, imported: true})
            RETURN DISTINCT document.id AS id, document.publishedAt AS publishedAt, document.url AS url,
                coalesce(document.decpIdentifiersValidated, false) AS identifiersValidated
            """, new { filename }, write: false, token);
        var row = rows.SingleOrDefault();
        return row is null ? null : new DecpPublication((string)row["id"], (string?)row["publishedAt"],
            (bool)row["identifiersValidated"], (string?)row["url"]);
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
                SET organization.decpSiren = party.siren, organization.decpIdentifierValidated = party.siren IS NOT NULL
                MERGE (record:OrganizationRecord {id: party.organizationId + ':' + document.id})
                ON CREATE SET record.organizationId = organization.id, record.documentId = document.id,
                    record.externalId = party.identifier, record.searchName = party.identifier
                SET record.siren = party.siren, record.siret = party.siret,
                    record.type = CASE WHEN party.siren IS NULL THEN 'Identifiant déclaré DECP (clé invalide)'
                        ELSE 'Identifiant juridique publié' END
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

    public async Task CompleteDecpAsync(string runId, string documentId, string? publishedAt, bool unchanged, string now,
        DecpCounts counts, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'decp'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            WITH state, run, document, COLLECT {
                UNWIND coalesce(state.currentDocumentIds, [state.currentDocumentId]) AS priorId
                MATCH (prior:SourceDocument {id: priorId})
                WHERE prior.filename <> document.filename
                RETURN prior.id
            } AS otherMonths
            SET state.currentDocumentIds = otherMonths + [document.id],
                state.currentDocumentId = document.id, state.publishedAt = $publishedAt,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null, state.records = $versions,
                run.finishedAt = $now, run.status = $status, run.publishedAt = $publishedAt,
                run.received = $occurrences, run.valid = $versions, run.duplicates = $occurrences - $versions,
                run.contracts = $contracts, document.imported = true, document.publishedAt = $publishedAt,
                document.decpIdentifiersValidated = true
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """, new
            {
                runId, documentId, publishedAt, now, status = unchanged ? "unchanged" : "succeeded",
                contracts = counts.Contracts, versions = counts.Versions, occurrences = counts.Occurrences
            }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication DECP a perdu son verrou.");
        }
    }

    public Task<Dictionary<string, object?>[]> ContractsAsync(string organizationId, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: document.id}) }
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
                WHERE document IN activeDocuments AND record.siren IS NOT NULL AND {{VisibleRecordProof}}
                    AND (document.connector <> 'decp' OR document.decpIdentifiersValidated = true)
                WITH DISTINCT record.siren AS siren, record.siret AS siret
                MATCH (actor:Organization {decpSiren: siren, decpIdentifierValidated: true})
                WHERE (siret IS NULL OR actor.id = 'decp:organization:siret:' + siret)
                    AND NOT EXISTS { MATCH (:Withdrawal {id: actor.id}) }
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
        "supplier {.id, identifier: split(supplier.id, ':')[-1], " +
        "identifierType: toUpper(split(supplier.id, ':')[-2]), " +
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
        ["identifier"] = identifier, ["siren"] = identifierValid ? identifier[..9] : null,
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
