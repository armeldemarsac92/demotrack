using System.Diagnostics;
using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed partial class GraphStore(IDriver driver)
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        string[] constraints =
        [
            "CREATE CONSTRAINT organization_id IF NOT EXISTS FOR (n:Organization) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT person_id IF NOT EXISTS FOR (n:Person) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT position_id IF NOT EXISTS FOR (n:Position) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT document_id IF NOT EXISTS FOR (n:SourceDocument) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT organization_record_id IF NOT EXISTS FOR (n:OrganizationRecord) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT import_id IF NOT EXISTS FOR (n:ImportRun) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT source_id IF NOT EXISTS FOR (n:SourceState) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT withdrawal_id IF NOT EXISTS FOR (n:Withdrawal) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT legal_text_id IF NOT EXISTS FOR (n:LegalText) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT decision_id IF NOT EXISTS FOR (n:Decision) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT declaration_id IF NOT EXISTS FOR (n:Declaration) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX organization_snapshot IF NOT EXISTS FOR (n:OrganizationRecord) ON (n.documentId)",
            "CREATE INDEX organization_siren IF NOT EXISTS FOR (n:OrganizationRecord) ON (n.siren)",
            "CREATE INDEX import_source IF NOT EXISTS FOR (n:ImportRun) ON (n.source)"
        ];
        foreach (var constraint in constraints)
        {
            await ExecuteAsync(constraint, null, write: true, cancellationToken);
        }
    }

    private async Task<List<IRecord>> ExecuteAsync(
        string cypher, object? parameters, bool write, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = write ? "write" : "read";
        using var activity = Telemetry.Activities.StartActivity(write ? "graph.write_batch" : "graph.query");
        activity?.SetTag("graph.operation", operation);
        var started = Stopwatch.GetTimestamp();
        await using var session = driver.AsyncSession(options => options.WithDatabase("neo4j"));
        try
        {
            async Task<List<IRecord>> RunAsync(IAsyncQueryRunner transaction)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cursor = await transaction.RunAsync(cypher, parameters ?? new { });
                var rows = await cursor.ToListAsync(cancellationToken);
                await cursor.ConsumeAsync();
                return rows;
            }

            var result = write
                ? await session.ExecuteWriteAsync(RunAsync)
                : await session.ExecuteReadAsync(RunAsync);
            activity?.SetTag("graph.result.count", result.Count);
            return result;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
        finally
        {
            Telemetry.GraphDuration.Record(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("operation", operation));
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken) =>
        await ExecuteAsync("RETURN 1", null, write: false, cancellationToken);
}
