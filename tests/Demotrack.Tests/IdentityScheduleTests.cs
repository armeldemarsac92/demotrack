using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityScheduleTests
{
    [PostgreSqlFact]
    public Task AScheduledSweepYieldsToPublicationAndResumesAtItsLastCommittedStep() =>
        WithDatabase(async (dataSource, db) =>
        {
            var service = new IdentityOperations(dataSource);
            Task<string?> Current() => db.QuerySingleOrDefaultAsync<string>("""
                SELECT phase FROM knowledge.identity_reconciliation_progress WHERE started_at IS NOT NULL
                """);
            Task<int> Completed() => db.QuerySingleAsync<int>(
                "SELECT count(*) FROM knowledge.identity_reconciliation_run WHERE scheduled");

            // A publisher already holding the decision lock must not be queued behind a sweep.
            await using (var publisher = await db.BeginTransactionAsync())
            {
                await db.ExecuteAsync(IdentityOperations.ResolutionLock, transaction: publisher);
                await db.ExecuteAsync("SELECT FROM knowledge.identity_audit_cursor FOR UPDATE", transaction: publisher);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Assert.True(await service.ReconcileNextAsync(timeout.Token));
                var audit = await new IdentityCandidateAudit(dataSource).AuditAsync(timeout.Token, scheduled: true);
                Assert.Equal(0, audit.Reviewed);
                Assert.False(audit.HasMore);
            }
            Assert.Null(await Current());
            Assert.True(await service.ReconcileNextAsync(default));
            Assert.Equal(IdentitySweep.Assignments, await Current());

            // Fail the next checkpoint. Neither its receipt nor its cursor may advance.
            await db.ExecuteAsync("""
                ALTER TABLE knowledge.identity_reconciliation_progress
                ADD CONSTRAINT interrupted CHECK (phase <> 'Holders')
                """);
            var error = await Assert.ThrowsAsync<PostgresException>(() => service.ReconcileNextAsync(default));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal(IdentitySweep.Assignments, await Current());
            Assert.Equal(0, await Completed());
            await db.ExecuteAsync("ALTER TABLE knowledge.identity_reconciliation_progress DROP CONSTRAINT interrupted");

            // An intervening decision needs a new generation, including the keys already visited.
            const string split = """
                [{"left":{"source":"first","sourceEntityId":"a"},"right":{"source":"second","sourceEntityId":"b"}}]
                """;
            Assert.Equal(1, await new IdentityExclusions(dataSource).ApplyAsync(false, new StringReader(split), default));
            var restarted = new IdentityOperations(dataSource);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (await restarted.ReconcileNextAsync(stop.Token))
                stop.Token.ThrowIfCancellationRequested();
            Assert.Equal(1, await Completed());
            Assert.True(await restarted.ReconcileNextAsync(stop.Token));
            while (await restarted.ReconcileNextAsync(stop.Token))
                stop.Token.ThrowIfCancellationRequested();
            Assert.Equal(2, await Completed());
            Assert.False(await service.ReconcileNextAsync(default));
            Assert.Equal(2, await Completed());
        });
}
