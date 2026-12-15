using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string LobbyingSource = LobbyingConnector.Source;

    public async Task WriteLobbyingAsync(string runId, SourceDocument document, IReadOnlyList<LobbyingOrganization> organizations,
        LobbyingCoverage coverage, CancellationToken token)
    {
        await WriteDocumentAsync(LobbyingSource, runId, document, token);

        var declarants = organizations.GroupBy(entry => LobbyingConnector.OrganizationId(entry.IdentifierType, entry.Identifier));
        await WriteLobbyingRowsAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            MERGE (organization:Organization {id: row.id})
            MERGE (record:OrganizationRecord {id: row.id + ':' + $documentId})
            SET record += row, record.id = row.id + ':' + $documentId, record.documentId = $documentId,
                record.organizationId = row.id
            MERGE (organization)-[:DESCRIBED_BY]->(record)
            MERGE (record)-[proof:SUPPORTED_BY]->(document)
            SET proof.locator = row.locators[0], proof.externalId = row.externalId, proof.nature = 'declaration'
            """, declarants.Select(DeclarantRow), token);

        var clients = organizations.SelectMany(organization => organization.Clients.Select(client => new Dictionary<string, object?>
        {
            ["declarantId"] = LobbyingConnector.OrganizationId(organization.IdentifierType, organization.Identifier),
            ["clientId"] = LobbyingConnector.OrganizationId(client.IdentifierType, client.Identifier),
            ["identifierType"] = client.IdentifierType,
            ["externalId"] = client.Identifier,
            ["name"] = client.Name,
            ["siren"] = LobbyingConnector.VerifiedSiren(client.IdentifierType, client.Identifier),
            ["isFormer"] = client.IsFormer,
            ["locator"] = client.Locator
        }));
        await WriteLobbyingRowsAsync(runId, document.Id,
            """
            UNWIND $rows AS row
            MATCH (organization:Organization {id: row.declarantId})
            MERGE (client:Organization {id: row.clientId})
            MERGE (organization)-[relation:DECLARED_LOBBYING_CLIENT {documentId: $documentId}]->(client)
            SET relation.name = row.name, relation.identifierType = row.identifierType, relation.externalId = row.externalId,
                relation.siren = row.siren, relation.isFormer = row.isFormer, relation.locator = row.locator
            """, clients, token);

        var exercises = organizations.SelectMany(organization =>
        {
            var organizationId = LobbyingConnector.OrganizationId(organization.IdentifierType, organization.Identifier);
            return organization.Exercises.Select(exercise => (OrganizationId: organizationId, Exercise: exercise));
        });
        await WriteLobbyingRowsAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            MATCH (organization:Organization {id: row.organizationId})
            MERGE (exercise:LobbyingExercise {id: row.id})
            ON CREATE SET exercise.externalId = row.externalId
            MERGE (organization)-[:FILED_LOBBYING_EXERCISE]->(exercise)
            MERGE (exercise)-[proof:SUPPORTED_BY]->(document)
            SET proof.startsAt = row.startsAt, proof.endsAt = row.endsAt, proof.publishedAt = row.publishedAt,
                proof.expenseBandEuro = row.expenseBandEuro, proof.locator = row.locator
            """, exercises.Select(entry => new Dictionary<string, object?>
            {
                ["id"] = ExerciseId(entry.OrganizationId, entry.Exercise.Identifier),
                ["organizationId"] = entry.OrganizationId,
                ["externalId"] = entry.Exercise.Identifier,
                ["startsAt"] = entry.Exercise.StartsAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["endsAt"] = entry.Exercise.EndsAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["publishedAt"] = PublicationDate(entry.Exercise.PublishedAt),
                ["expenseBandEuro"] = entry.Exercise.ExpenseBandEuro,
                ["locator"] = entry.Exercise.Locator
            }), token);

        var activities = exercises.SelectMany(entry => entry.Exercise.Activities.Select(activity => new Dictionary<string, object?>
        {
            ["id"] = $"{entry.OrganizationId}:activity:{Uri.EscapeDataString(activity.Identifier)}",
            ["externalId"] = activity.Identifier,
            ["organizationId"] = entry.OrganizationId,
            ["exerciseId"] = ExerciseId(entry.OrganizationId, entry.Exercise.Identifier),
            ["subject"] = activity.Subject,
            ["publishedAt"] = PublicationDate(activity.PublishedAt),
            ["domains"] = activity.Domains,
            ["locator"] = activity.Locator,
            ["actions"] = activity.Actions.Select(action => new Dictionary<string, object?>
            {
                ["types"] = action.Types,
                ["publicOfficialCategories"] = action.PublicOfficialCategories,
                ["decisionTypes"] = action.DecisionTypes,
                ["beneficiaries"] = action.Beneficiaries,
                ["locator"] = action.Locator
            }).ToArray()
        }));
        await WriteLobbyingRowsAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            UNWIND $rows AS row
            MATCH (organization:Organization {id: row.organizationId}), (exercise:LobbyingExercise {id: row.exerciseId})
            MERGE (activity:LobbyingActivity {id: row.id})
            ON CREATE SET activity.externalId = row.externalId
            MERGE (organization)-[:DECLARED]->(activity)
            MERGE (exercise)-[:LISTS_LOBBYING_ACTIVITY {documentId: $documentId}]->(activity)
            MERGE (activity)-[proof:SUPPORTED_BY]->(document)
            SET proof.subject = row.subject, proof.publishedAt = row.publishedAt, proof.domains = row.domains,
                proof.locator = row.locator
            WITH activity, row
            CALL (activity, row) {
                UNWIND row.actions AS action
                MERGE (entry:LobbyingAction {id: $documentId + ':' + action.locator})
                SET entry += action
                MERGE (activity)-[:DESCRIBES_LOBBYING_ACTION {documentId: $documentId}]->(entry)
            }
            """, activities, token);

        await WriteOwnedAsync(runId, document.Id,
            """
            MATCH (document:SourceDocument {id: $documentId})
            WITH document,
                COUNT { (document)<-[:SUPPORTED_BY]-(:OrganizationRecord) } AS declarants,
                COUNT { (document)<-[:SUPPORTED_BY]-(:LobbyingExercise) } AS exercises,
                COUNT { (document)<-[:SUPPORTED_BY]-(:LobbyingActivity) } AS activities,
                COUNT { ()-[:DECLARED_LOBBYING_CLIENT {documentId: $documentId}]->() } AS clients
            WHERE declarants = $declarants AND exercises = $exercises AND activities = $activities AND clients = $clients
            SET document.declarants = declarants, document.exercises = exercises, document.activities = activities,
                document.clients = clients, document.lobbyingLastModified = $lastModified
            """, new Dictionary<string, object?>
            {
                ["declarants"] = coverage.Declarants,
                ["exercises"] = coverage.Exercises,
                ["activities"] = coverage.Activities,
                ["clients"] = coverage.Clients,
                ["lastModified"] = coverage.LastModified
            }, token, LobbyingSource);
    }

    public async Task<LobbyingCoverage> LobbyingCoverageAsync(string documentId, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {id: $documentId, connector: $source})
            RETURN document.declarants AS declarants, document.exercises AS exercises, document.activities AS activities,
                document.clients AS clients, document.lobbyingLastModified AS lastModified
            """, new { documentId, source = LobbyingSource }, write: false, token);
        var row = rows.Single();
        return new LobbyingCoverage(checked((int)(long)row["declarants"]), checked((int)(long)row["exercises"]),
            checked((int)(long)row["activities"]), checked((int)(long)row["clients"]), row["lastModified"] as string);
    }

    public Task AcceptLobbyingSnapshotAsync(string runId, SourceDocument document, bool unchanged, string now, int received,
        int duplicates, LobbyingCoverage coverage, CancellationToken token) =>
        AcceptSnapshotAsync(LobbyingSource, runId, document, unchanged, now, document.PublishedAt, positions: 0,
            new Dictionary<string, object?>
            {
                ["received"] = received,
                ["valid"] = coverage.Declarants,
                ["rejected"] = 0,
                ["duplicates"] = duplicates,
                ["exercises"] = coverage.Exercises,
                ["activities"] = coverage.Activities,
                ["clients"] = coverage.Clients
            }, token, records: coverage.Declarants, exportLastModified: coverage.LastModified);

    public Task<Dictionary<string, object?>[]> LobbyingActivitiesAsync(string organizationId, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization {id: $organizationId})-[:DECLARED]->(activity:LobbyingActivity)
            MATCH (activity)-[proof:SUPPORTED_BY]->(document)
            MATCH (exercise:LobbyingExercise)-[:LISTS_LOBBYING_ACTIVITY {documentId: document.id}]->(activity)
            MATCH (exercise)-[exerciseProof:SUPPORTED_BY]->(document)
            WHERE state.id = 'lobbying' AND {{VisibleOrganization}}
                AND NOT EXISTS { MATCH (:Withdrawal {id: activity.id}) }
                AND NOT EXISTS { MATCH (:Withdrawal {id: exercise.id}) }
            WITH activity, proof, exercise, exerciseProof, document
            ORDER BY exerciseProof.endsAt DESC, proof.publishedAt DESC, activity.id SKIP $skip LIMIT $limit
            RETURN activity {
                .id, .externalId, subject: proof.subject, publishedAt: proof.publishedAt, domains: proof.domains,
                exercise: {{LobbyingExerciseData}},
                actions: COLLECT {
                    MATCH (activity)-[:DESCRIBES_LOBBYING_ACTION {documentId: document.id}]->(action:LobbyingAction)
                    RETURN action { .types, .publicOfficialCategories, .decisionTypes, .beneficiaries, sources: [
                        document {.*, externalId: activity.externalId, locator: action.locator, nature: 'declaration'}
                    ] } AS occurrence ORDER BY action.locator
                },
                sources: [document {.*, externalId: activity.externalId, locator: proof.locator, nature: 'declaration',
                    publishedAt: proof.publishedAt}]
            } AS data
            """, new { organizationId, skip, limit }, token);

    private const string LobbyingExerciseData =
        "exercise {.id, .externalId, startsAt: exerciseProof.startsAt, endsAt: exerciseProof.endsAt, " +
        "publishedAt: exerciseProof.publishedAt, expenseBandEuro: exerciseProof.expenseBandEuro, " +
        "sources: [document {.*, externalId: toString(exercise.externalId), locator: exerciseProof.locator, " +
        "nature: 'declaration', publishedAt: exerciseProof.publishedAt}]}";

    public Task<Dictionary<string, object?>[]> LobbyingExercisesAsync(string organizationId, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization {id: $organizationId})-[:FILED_LOBBYING_EXERCISE]->(exercise:LobbyingExercise)
            MATCH (exercise)-[exerciseProof:SUPPORTED_BY]->(document)
            WHERE state.id = 'lobbying' AND {{VisibleOrganization}}
                AND NOT EXISTS { MATCH (:Withdrawal {id: exercise.id}) }
            RETURN {{LobbyingExerciseData}} AS data
            ORDER BY data.endsAt DESC, data.id SKIP $skip LIMIT $limit
            """, new { organizationId, skip, limit }, token);

    public Task<Dictionary<string, object?>[]> LobbyingClientsAsync(string organizationId, int skip, int limit, CancellationToken token) =>
        MapsAsync(
            ActiveSnapshot +
            $$"""
            MATCH (organization:Organization {id: $organizationId})
                -[relation:DECLARED_LOBBYING_CLIENT {documentId: document.id}]->(client:Organization)
            WHERE state.id = 'lobbying' AND {{VisibleOrganization}}
                AND NOT EXISTS { MATCH (:Withdrawal {id: client.id}) }
            RETURN client { .id, name: relation.name, identifierType: relation.identifierType, externalId: relation.externalId,
                siren: relation.siren, isFormer: relation.isFormer, sources: [
                    document {.*, externalId: relation.externalId, locator: relation.locator, nature: 'declaration'}
                ] } AS data
            ORDER BY data.name, data.id SKIP $skip LIMIT $limit
            """, new { organizationId, skip, limit }, token);

    private async Task WriteLobbyingRowsAsync(string runId, string documentId, string cypher,
        IEnumerable<Dictionary<string, object?>> rows, CancellationToken token)
    {
        foreach (var batch in rows.Chunk(500))
        {
            await WriteOwnedAsync(runId, documentId, cypher, new Dictionary<string, object?> { ["rows"] = batch },
                token, LobbyingSource);
        }
    }

    private static Dictionary<string, object?> DeclarantRow(IGrouping<string, LobbyingOrganization> rows)
    {
        var first = rows.First();
        var siren = LobbyingConnector.VerifiedSiren(first.IdentifierType, first.Identifier);
        var names = rows.Select(row => row.Name).Distinct(StringComparer.Ordinal).ToArray();
        var categories = rows.Select(row => row.Category).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return new Dictionary<string, object?>
        {
            ["id"] = rows.Key,
            ["name"] = first.Name,
            ["type"] = categories.Length == 1 ? categories[0] : "Représentant d’intérêts",
            ["identifierType"] = first.IdentifierType,
            ["externalId"] = first.Identifier,
            ["siren"] = siren,
            ["sectors"] = rows.SelectMany(row => row.Sectors).Distinct(StringComparer.Ordinal).ToArray(),
            ["lobbyingCategories"] = categories,
            ["locators"] = rows.Select(row => row.Locator).ToArray(),
            ["searchName"] = $"{string.Join(' ', names)} {siren}"
        };
    }

    private static string ExerciseId(string organizationId, long exerciseId) =>
        $"{organizationId}:exercise:{exerciseId.ToString(CultureInfo.InvariantCulture)}";

    private static string? PublicationDate(string? value) =>
        DateTime.TryParseExact(value, "dd/MM/yyyy 'à' HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var parsed) ? parsed.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : value;
}
