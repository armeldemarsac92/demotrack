using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task WriteCadaAsync(string runId, CadaSubmission submission, CancellationToken token)
    {
        await WriteDocumentAsync(CadaConnector.Source, runId, submission.Document, token);
        await WriteOwnedAsync(runId, submission.Document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            SET document.reviewStatus = 'needs_verification', document.origin = $origin, document.kind = $kind,
                document.locator = $locator, document.communicatedAt = $communicatedAt, document.updatedAt = $updatedAt
            WITH document
            CALL (document) {
                UNWIND $rows AS row
                MERGE (assertion:CadaAssertion {id: row.id})
                ON CREATE SET assertion += row, assertion.reviewStatus = 'needs_verification'
                MERGE (assertion)-[:SUPPORTED_BY]->(document)
            }
            """,
            new Dictionary<string, object?>
            {
                ["origin"] = submission.Origin, ["kind"] = submission.Kind, ["locator"] = submission.Locator,
                ["communicatedAt"] = submission.CommunicatedAt, ["updatedAt"] = submission.UpdatedAt,
                ["rows"] = submission.Assertions.Select(assertion => new Dictionary<string, object?>
                {
                    ["id"] = assertion.Id, ["reference"] = assertion.Reference, ["locator"] = assertion.Locator,
                    ["role"] = assertion.Role, ["organization"] = assertion.Organization,
                    ["givenName"] = assertion.GivenName, ["familyName"] = assertion.FamilyName,
                    ["sourcePersonReference"] = assertion.SourcePersonReference, ["scope"] = assertion.Scope,
                    ["startsAt"] = assertion.StartsAt, ["endsAt"] = assertion.EndsAt
                }).ToArray()
            }, token, CadaConnector.Source);
    }

    public async Task WriteInpiAsync(string runId, InpiCompany company, CancellationToken token)
    {
        await WriteDocumentAsync(InpiConnector.Source, runId, company.Document, token);
        await WriteOwnedAsync(runId, company.Document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            MERGE (company:InpiReviewedRecord {id: $documentId})
            SET company += $properties, company.reviewStatus = 'needs_verification'
            MERGE (company)-[:SUPPORTED_BY]->(document)
            """,
            new Dictionary<string, object?>
            {
                ["properties"] = new Dictionary<string, object?>
                {
                    ["siren"] = company.Siren, ["name"] = company.Denomination,
                    ["acronym"] = company.Acronym, ["legalForm"] = company.LegalForm,
                    ["creationDate"] = DateText(company.CreationDate), ["dissolutionDate"] = DateText(company.DissolutionDate),
                    ["sourceUpdatedAt"] = company.SourceUpdatedAt?.ToString("O"), ["locator"] = InpiCompany.Locator,
                    ["corporateMandates"] = JsonSerializer.Serialize(company.CorporateMandates)
                }
            }, token, InpiConnector.Source);
    }
}
