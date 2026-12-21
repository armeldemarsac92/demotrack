using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityReviewFamiliesTests
{
    private const string FamilyKind = "fixture-declaration";

    [PostgreSqlFact]
    public Task LocalScopesResumeAndAcknowledgeTheirOwnEvidenceWithExternalSyncDisabled() =>
        WithDatabase(async (dataSource, db) =>
        {
            await db.ExecuteAsync("""
                CREATE TABLE fixture_review_window (
                    scope text PRIMARY KEY, inputs bigint NOT NULL, generation bigint NOT NULL,
                    expires_at timestamptz NOT NULL
                );
                CREATE TABLE fixture_review_piece (
                    scope text NOT NULL, number text NOT NULL, admissible boolean NOT NULL,
                    PRIMARY KEY (scope, number)
                );
                CREATE TABLE fixture_review_publication (
                    scope text NOT NULL, number text NOT NULL, PRIMARY KEY (scope, number)
                );
                CREATE TABLE fixture_review_acknowledgement (
                    scope text NOT NULL, generation bigint NOT NULL, PRIMARY KEY (scope, generation)
                );
                INSERT INTO fixture_review_window VALUES
                    ('first', 10, 1, statement_timestamp() + interval '1 hour'),
                    ('second', 20, 1, statement_timestamp() + interval '2 hours');
                INSERT INTO fixture_review_piece VALUES
                    ('first', 'a', false), ('first', 'b', true), ('first', 'c', false),
                    ('second', 'a', false), ('second', 'b', true);
                """);

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:Enabled"] = "false"
            }).Build();
            Assert.Empty(EnrichmentCatalog.Scheduled(config));
            await using var first = Services(dataSource, config);
            var audit = Assert.Single(first.GetServices<EnrichmentJob>(), job => job.Kind == "identity-candidates");
            Assert.Equal("idle", await audit.Run(first, default));
            await using var replica = Services(dataSource, config);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;

            Task<string> Run(IServiceProvider services, string scope) =>
                Job(services, scope).Run(services, token);
            async Task Drain(IServiceProvider services, string scope)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var outcome = await Run(services, scope);
                    if (outcome == "idle")
                        return;
                    Assert.Equal("more", outcome);
                    await Task.Delay(TimeSpan.FromMilliseconds(20), token);
                }
            }
            async Task<string[]> Published(string scope) => (await db.QueryAsync<string>("""
                SELECT number FROM fixture_review_publication WHERE scope = @scope ORDER BY number
                """, new { scope })).ToArray();
            async Task<long[]> Acknowledged(string scope) => (await db.QueryAsync<long>("""
                SELECT generation FROM fixture_review_acknowledgement WHERE scope = @scope ORDER BY generation
                """, new { scope })).ToArray();
            Task<string?> Cursor(string scope) => db.QuerySingleOrDefaultAsync<string>("""
                SELECT last_key FROM knowledge.identity_reconciliation_progress
                WHERE family = @FamilyKind AND scope = @scope AND started_at IS NOT NULL
                """, new { FamilyKind, scope });

            Assert.Null(Job(first, "first").Source);
            Assert.Null(Job(first, "second").Source);
            Assert.Equal("more", await Run(first, "first"));
            Assert.Equal("a", await Cursor("first"));
            Assert.Empty(await Published("first"));

            // Interrupt after the second page has written a valid publication.
            await db.ExecuteAsync("""
                ALTER TABLE knowledge.identity_reconciliation_progress ADD CONSTRAINT fixture_interrupted_page
                CHECK (family <> 'fixture-declaration' OR scope <> 'first' OR last_key IS DISTINCT FROM 'b')
                """);
            var interrupted = await Assert.ThrowsAsync<PostgresException>(() => Run(replica, "first"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, interrupted.SqlState);
            Assert.Equal("a", await Cursor("first"));
            Assert.Empty(await Published("first"));
            Assert.Empty(await Acknowledged("first"));

            await Task.WhenAll(Drain(first, "second"), Drain(replica, "second"));
            Assert.Equal(new[] { "b" }, await Published("second"));
            Assert.Equal(new long[] { 1 }, await Acknowledged("second"));
            Assert.Equal("a", await Cursor("first"));

            // A new local delivery refreshes a piece already reviewed, while the source inputs stay stable.
            await db.ExecuteAsync("""
                UPDATE fixture_review_window SET generation = 2 WHERE scope = 'first';
                UPDATE fixture_review_piece SET admissible = true WHERE scope = 'first' AND number = 'a';
                ALTER TABLE knowledge.identity_reconciliation_progress DROP CONSTRAINT fixture_interrupted_page;
                """);
            Assert.Equal("more", await Run(replica, "first"));
            Assert.Equal("b", await Cursor("first"));
            await Run(first, "first");
            Assert.Null(await Cursor("first"));
            Assert.Equal(new[] { "b" }, await Published("first"));
            Assert.Equal(new long[] { 1 }, await Acknowledged("first"));

            await Task.WhenAll(Drain(first, "first"), Drain(replica, "first"));
            Assert.Equal(new[] { "a", "b" }, await Published("first"));
            Assert.Equal(new long[] { 1, 2 }, await Acknowledged("first"));
            Assert.Equal(new[] { "b" }, await Published("second"));
            Assert.Equal(new long[] { 1 }, await Acknowledged("second"));
            Assert.Equal("idle", await Run(first, "first"));
            Assert.Equal("idle", await Run(replica, "second"));

            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_reconciliation_progress p
                JOIN fixture_review_window w USING (scope)
                WHERE p.family = @FamilyKind AND p.next_run_at = w.expires_at AND p.inputs = w.inputs
                """, new { FamilyKind }));

            // The first scope expires between pages, while the other one remains valid.
            await db.ExecuteAsync("""
                UPDATE knowledge.identity_reconciliation_progress SET next_run_at = statement_timestamp()
                WHERE family = @FamilyKind AND scope = 'first';
                """, new { FamilyKind });
            Assert.Equal("more", await Run(first, "first"));
            await db.ExecuteAsync("""
                UPDATE fixture_review_window SET expires_at = statement_timestamp() - interval '1 second'
                WHERE scope = 'first';
                UPDATE knowledge.identity_reconciliation_progress p
                SET started_at = w.expires_at - interval '1 second', expires_at = w.expires_at
                FROM fixture_review_window w
                WHERE p.family = @FamilyKind AND p.scope = w.scope AND p.scope = 'first';
                """, new { FamilyKind });
            Assert.Equal("more", await Run(replica, "first"));
            Assert.DoesNotContain("b", await Published("first"));
            Assert.Equal("idle", await Run(first, "second"));
            Assert.Equal("idle", await Run(first, "first"));
            await Drain(replica, "first");
            Assert.Empty(await Published("first"));
            Assert.Equal(new[] { "b" }, await Published("second"));
            Assert.Equal(new long[] { 1, 2 }, await Acknowledged("first"));
            Assert.Equal(new long[] { 1 }, await Acknowledged("second"));
        });

    private static EnrichmentJob Job(IServiceProvider services, string scope) =>
        services.GetServices<EnrichmentJob>().Single(job => job.Kind == $"{FamilyKind}/{scope}");

    private static ServiceProvider Services(NpgsqlDataSource dataSource, IConfiguration config)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(dataSource).AddSingleton(config);
        IdentityJobs.Register(services);
        IdentityJobs.RegisterLocal(services, new FixtureDeclarationReview("first"));
        IdentityJobs.RegisterLocal(services, new FixtureDeclarationReview("second"));
        return services.BuildServiceProvider();
    }

    private sealed class FixtureDeclarationReview(string scope) : IdentityReviewFamily(FamilyKind, scope, "pieces")
    {
        internal override Task<IdentityReviewWindow?> InspectAsync(IdentityReviewSession session, DateTime startedAt) =>
            session.Db.QuerySingleOrDefaultAsync<IdentityReviewWindow>(session.Command("""
                SELECT w.inputs AS "Inputs",
                       CASE WHEN w.expires_at > @startedAt THEN w.expires_at END AS "ExpiresAt",
                       CASE WHEN a.generation IS NULL THEN jsonb_build_object('generation', w.generation)::text END AS "Pending"
                FROM fixture_review_window w
                LEFT JOIN fixture_review_acknowledgement a USING (scope, generation)
                WHERE w.scope = @Scope
                """, new { Scope, startedAt }));

        internal override async Task<bool> AdvanceAsync(IdentityReviewSession session, IdentitySweep sweep)
        {
            var keys = (await session.Db.QueryAsync<string>(session.Command("""
                SELECT number FROM fixture_review_piece
                WHERE scope = @Scope AND (@LastKey::text IS NULL OR number > @LastKey)
                ORDER BY number LIMIT 2
                """, new { Scope, sweep.LastKey }))).ToArray();
            if (keys.Length == 0)
                return false;

            await session.Db.ExecuteAsync(session.Command("""
                DELETE FROM fixture_review_publication WHERE scope = @Scope AND number = @number;
                INSERT INTO fixture_review_publication
                SELECT p.scope, p.number FROM fixture_review_piece p JOIN fixture_review_window w USING (scope)
                WHERE p.scope = @Scope AND p.number = @number AND p.admissible AND w.expires_at > statement_timestamp();
                """, new { Scope, number = keys[0] }));
            sweep.LastKey = keys.Length > 1 ? keys[0] : null;
            return keys.Length > 1;
        }

        internal override async Task AcknowledgeAsync(IdentityReviewSession session, IdentitySweep sweep)
        {
            if (sweep.Pending is not null)
                await session.Db.ExecuteAsync(session.Command("""
                    INSERT INTO fixture_review_acknowledgement VALUES (@Scope, (@Pending::jsonb ->> 'generation')::bigint)
                    """, new { Scope, sweep.Pending }));
        }
    }
}
