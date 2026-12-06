using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<bool> HasDocumentedSirenAsync(string siren, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {siren: $siren})-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}}
            RETURN organization.id LIMIT 1
            """, new { siren }, write: false, token);
        return rows.Count > 0;
    }

    public async Task WriteEntrepriseAsync(string runId, EntrepriseRecord entry, CancellationToken token)
    {
        await WriteDocumentAsync(EntrepriseConnector.Source, runId, entry.Document, token);
        await WriteOwnedAsync(runId, entry.Document.Id,
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {siren: $siren})-[recordProof:SUPPORTED_BY]->(document)
            WHERE {{VisibleOrganization}} AND {{VisibleRecordProof}}
            WITH DISTINCT organization
            MATCH (registry:SourceDocument {id: $documentId})
            MERGE (organization)-[identity:REGISTERED_AS]->(registry)
            SET identity += $metadata
            """,
            new Dictionary<string, object?>
            {
                ["siren"] = entry.Siren,
                ["metadata"] = new Dictionary<string, object?>
                {
                    ["siren"] = entry.Siren, ["name"] = entry.Denomination,
                    ["acronym"] = entry.Sigle, ["activityCode"] = entry.ActivitePrincipale,
                    ["legalForm"] = entry.NatureJuridique, ["administrativeStatus"] = entry.EtatAdministratif,
                    ["createdAt"] = entry.DateCreation?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["closedAt"] = entry.DateFermeture?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["headquartersSiret"] = entry.SiretSiege, ["locator"] = EntrepriseRecord.Locator
                }
            }, token, EntrepriseConnector.Source);
    }

    public async Task CompleteEntrepriseAsync(
        string runId, string documentId, bool unchanged, string now, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'entreprises'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            SET state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null,
                run.finishedAt = $now, run.status = $status, run.received = 1, run.valid = 1,
                run.rejected = 0, run.unresolved = 0, run.duplicates = 0, document.imported = true
            WITH run, document
            CALL (document) {
                MATCH ()-[identity:REGISTERED_AS]->(document)
                SET identity.lastObservedAt = $now
            }
            MERGE (run)-[:USED]->(document)
            RETURN run.id AS id
            """, new { runId, documentId, now, status = unchanged ? "unchanged" : "succeeded" }, write: true, token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication de l’identité juridique a perdu son verrou.");
        }
    }
}
