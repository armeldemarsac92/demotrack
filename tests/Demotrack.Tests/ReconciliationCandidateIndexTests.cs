using Dapper;
using Demotrack.Canonical;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class ReconciliationCandidateIndexTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task LeBudgetCompteLesRepresentantsDistinctsDansLePerimetreAutorise()
    {
        var token = CancellationToken.None;
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_candidates_" + Guid.NewGuid().ToString("N")[..24],
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var batchId = Guid.NewGuid();
            await connection.ExecuteAsync("""
                WITH source AS (
                    INSERT INTO ingestion.source (key, revision)
                    VALUES ('test-reconciliation-candidates', 1)
                    RETURNING key
                ), document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url,
                        license, collected_at, sha256)
                    SELECT key, '1', '1', 'Test', 'Reconciliation candidates', 'https://example.test',
                           'test', statement_timestamp(), repeat('a', 64)
                    FROM source
                    RETURNING id, source
                ), batch AS (
                    INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
                    SELECT @BatchId, source, 1, id, 1, 1021, 0
                    FROM document
                    RETURNING id
                ), observations AS (
                    INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                        assertion_kind, visibility, document_references)
                    SELECT batch.id, number::text, number::text, 'person', number::text,
                           'official_record', CASE WHEN number = 1021 THEN 'restricted' ELSE 'public' END,
                           ARRAY['https://example.test']
                    FROM batch CROSS JOIN generate_series(1, 1021) AS number
                    RETURNING id, visibility, external_id::int AS number
                )
                INSERT INTO knowledge.reconciliation_candidate_evidence (visibility_scope, target_kind,
                    block_kind, block_value, representative, observation_id)
                SELECT visibility, 'person', 'name', 'camille martin', lpad(number::text, 2, '0'), id
                FROM observations WHERE number BETWEEN 1 AND 11
                UNION ALL
                SELECT visibility, 'person', 'reference', 'source-id', lpad(number::text, 2, '0'), id
                FROM observations WHERE number BETWEEN 11 AND 21
                UNION ALL
                SELECT visibility, 'person', 'name', 'camille martin', '01', id
                FROM observations WHERE number BETWEEN 22 AND 1020
                UNION ALL
                SELECT visibility, 'person', 'reference', 'source-id', 'restricted-person', id
                FROM observations WHERE number = 1021
                """, new { BatchId = batchId });

            async Task<Candidate[]> ReadCandidates(string scope = "public", string? exclude = null) =>
                (await connection.QueryAsync<Candidate>("""
                    SELECT representative AS Representative, observation_id AS ObservationId,
                           matching_block_kinds AS MatchingBlockKinds
                    FROM knowledge.reconciliation_candidates(@scope, 'person', ARRAY[
                        ROW('name', 'camille martin')::knowledge.reconciliation_block_key,
                        ROW('reference', 'source-id')::knowledge.reconciliation_block_key
                    ], CAST(@exclude AS text))
                    """, new { scope, exclude })).ToArray();

            var crowded = await ReadCandidates();
            Assert.Equal(Enumerable.Range(1, 21).Select(number => $"{number:D2}"),
                crowded.Select(candidate => candidate.Representative));
            var shared = Assert.Single(crowded, candidate => candidate.Representative == "11");
            Assert.Equal(new[] { "name", "reference" }, shared.MatchingBlockKinds.Cast<string>());
            Assert.Equal("11", await connection.QuerySingleAsync<string>(
                "SELECT external_id FROM ingestion.observation WHERE id = @ObservationId", new { shared.ObservationId }));
            Assert.Equal("restricted-person", Assert.Single(await ReadCandidates("restricted")).Representative);

            var excludingSelf = await ReadCandidates(exclude: "01");
            Assert.Equal(20, excludingSelf.Length);
            Assert.DoesNotContain(excludingSelf, candidate => candidate.Representative == "01");
            Assert.Contains(excludingSelf, candidate => candidate.Representative == "21");

            Assert.Equal(1, await connection.ExecuteAsync(
                "DELETE FROM ingestion.observation WHERE batch_id = @BatchId AND external_id = '21'",
                new { BatchId = batchId }));
            Assert.Equal(Enumerable.Range(1, 20).Select(number => $"{number:D2}"),
                (await ReadCandidates()).Select(candidate => candidate.Representative));

            await AssertStopsEnumeratingAtBudget(connection, batchId);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private static async Task AssertStopsEnumeratingAtBudget(NpgsqlConnection connection, Guid batchId)
    {
        await connection.ExecuteAsync("""
            INSERT INTO knowledge.reconciliation_candidate_evidence (visibility_scope, target_kind,
                block_kind, block_value, representative, observation_id)
            SELECT 'public', 'person', block.kind, 'exhaustion-test',
                   block.kind || ':' || observation.external_id, observation.id
            FROM ingestion.observation AS observation
            CROSS JOIN unnest(ARRAY['name', 'reference', 'organization']) AS block(kind)
            WHERE observation.batch_id = @BatchId AND observation.external_id::int BETWEEN 22 AND 42
            """, new { BatchId = batchId });

        // Measure evidence reads instead of timing. A probe for a selected representative in a
        // disjoint block returns no index tuples, while enumerating that block returns 21.
        await connection.ExecuteAsync("SET enable_seqscan = off");
        await connection.ExecuteAsync("SET enable_bitmapscan = off");
        async Task<long> ReadIndexTuples()
        {
            await connection.ExecuteAsync("SELECT pg_stat_force_next_flush()");
            return await connection.QuerySingleAsync<long>("""
                SELECT idx_tup_read
                FROM pg_stat_user_indexes
                WHERE schemaname = 'knowledge' AND indexrelname = 'reconciliation_candidate_evidence_pkey'
                """);
        }

        Task<long> CountCandidates(string laterBlockValue) => connection.QuerySingleAsync<long>("""
            SELECT count(*)
            FROM knowledge.reconciliation_candidates('public', 'person', ARRAY(
                SELECT ROW(kind, CASE WHEN priority = 1 THEN 'exhaustion-test' ELSE @laterBlockValue END)
                    ::knowledge.reconciliation_block_key
                FROM unnest(ARRAY['name', 'reference', 'organization']) WITH ORDINALITY AS blocks(kind, priority)
                ORDER BY priority
            ))
            """, new { laterBlockValue });

        var before = await ReadIndexTuples();
        Assert.Equal(21, await CountCandidates("empty"));
        var afterEmptyBlocks = await ReadIndexTuples();
        Assert.True(afterEmptyBlocks > before);
        Assert.Equal(21, await CountCandidates("exhaustion-test"));
        var afterPopulatedBlocks = await ReadIndexTuples();
        Assert.Equal(afterEmptyBlocks - before, afterPopulatedBlocks - afterEmptyBlocks);
    }

    private sealed record Candidate(string Representative, long ObservationId, Array MatchingBlockKinds);

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }
}
