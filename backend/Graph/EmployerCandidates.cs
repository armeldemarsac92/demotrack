namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    public async Task<(string Key, string Name)[]> EmployerNamesToCheckAsync(CancellationToken token)
    {
        var rows = await ExecuteAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
                -[recordProof:SUPPORTED_BY]->(document)
            WHERE document.connector = 'biographies' AND record.type = 'Entreprise privée' AND record.siren IS NULL
                AND size(trim(record.name)) >= 3 AND size(trim(record.name)) <= 180
                AND {{VisibleOrganization}} AND {{VisibleRecordProof}}
            WITH toLower(trim(record.name)) AS key, min(trim(record.name)) AS name
            OPTIONAL MATCH (candidate:EmployerCandidateSearch {id: key})
            WITH key, name, candidate
            WHERE candidate.checkedAt IS NULL OR datetime(candidate.checkedAt) <= datetime() - duration('P30D')
            RETURN key, name ORDER BY coalesce(candidate.checkedAt, ''), key LIMIT 5
            """, null, write: false, token);
        return rows.Select(row => ((string)row["key"], (string)row["name"])).ToArray();
    }

    public async Task RecordEmployerCandidatesAsync(string key, string url, string[] sirens, string now, CancellationToken token)
    {
        await ExecuteAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization)-[:DESCRIBED_BY]->(record:OrganizationRecord {documentId: document.id})
                -[recordProof:SUPPORTED_BY]->(document)
            WHERE document.connector IN ['biographies', 'hatvp'] AND record.siren IS NULL
                AND toLower(trim(record.name)) = $key AND {{VisibleOrganization}} AND {{VisibleRecordProof}}
            WITH document, record
            MERGE (search:EmployerCandidateSearch {id: $key})
            SET search.checkedAt = $now, search.providerUrl = $url, search.sirens = $sirens, search.status = 'unresolved'
            MERGE (record)-[:HAS_IDENTIFIER_CANDIDATES]->(search)
            MERGE (search)-[:BASED_ON]->(document)
            """, new { key, url, sirens, now }, write: true, token);
    }
}
