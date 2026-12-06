using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private static string PrepareCadaProjection(string? payload, Dictionary<string, object?> parameters)
    {
        var submission = payload is null ? null : JsonSerializer.Deserialize<CadaSubmission>(payload);
        parameters["documentProperties"] = submission is null ? new Dictionary<string, object?>()
            : SourceDocumentProperties(submission.Document);
        parameters["origin"] = submission?.Origin;
        parameters["kind"] = submission?.Kind;
        parameters["locator"] = submission?.Locator;
        parameters["communicatedAt"] = submission?.CommunicatedAt;
        parameters["updatedAt"] = submission?.UpdatedAt;
        parameters["rows"] = submission?.Assertions.Select(assertion => new Dictionary<string, object?>
        {
            ["id"] = assertion.Id, ["reference"] = assertion.Reference, ["locator"] = assertion.Locator,
            ["role"] = assertion.Role, ["organization"] = assertion.Organization,
            ["givenName"] = assertion.GivenName, ["familyName"] = assertion.FamilyName,
            ["sourcePersonReference"] = assertion.SourcePersonReference, ["scope"] = assertion.Scope,
            ["startsAt"] = assertion.StartsAt, ["endsAt"] = assertion.EndsAt
        }).ToArray() ?? [];

        return """
            SET document += $documentProperties, document.collectedAt = event.observedAt,
                document.reviewStatus = 'needs_verification', document.origin = $origin, document.kind = $kind,
                document.locator = $locator, document.communicatedAt = $communicatedAt, document.updatedAt = $updatedAt
            WITH document, collection, [row IN $rows WHERE NOT EXISTS {
                MATCH (:Withdrawal {id: row.id})
            }] AS eligible
            CALL (collection, eligible) {
                MATCH (removed:CadaAssertion)-[:SUPPORTED_BY]->(prior:SourceDocument {connector: 'cada'})
                WHERE prior.id STARTS WITH collection.id + ':' AND NOT removed.id IN [row IN eligible | row.id]
                WITH DISTINCT removed
                DETACH DELETE removed
            }
            UNWIND eligible AS row
            MERGE (assertion:CadaAssertion {id: row.id})
            ON CREATE SET assertion.reviewStatus = 'needs_verification'
            SET assertion += row
            MERGE (assertion)-[:SUPPORTED_BY]->(document)
            """;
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
