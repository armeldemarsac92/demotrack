using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityOperationsTests
{
    [PostgreSqlFact]
    public Task AuditAndExclusionPreserveSourceIdentityAndFirstProofAcrossRestore() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string authority = "assemblee";
            const string archive = "assemblee-archives";
            const string key = "assemblee:person:PA999991";
            var audit = new IdentityCandidateAudit(dataSource);
            var exclusions = new IdentityExclusions(dataSource);
            var manifest = """
                [{
                  "left": {"source":"assemblee","sourceEntityId":"assemblee:person:PA999991"},
                  "right":{"source":"assemblee-archives","sourceEntityId":"assemblee:person:PA999991"},
                  "reason":"Vérification d’une homonymie"
                }]
                """;
            Task<int> Exclude(bool restore) => exclusions.ApplyAsync(restore, new StringReader(manifest), default);

            Assert.Equal(1, await Exclude(false));
            Assert.Equal(0, await Exclude(false));
            PersonObservation Person(string pa) => new(
                new ObservationEvidence(pa, "fiche", "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: pa),
                "assemblee:person:" + pa, "Camille", "Exemple", IdentifierAuthority: authority);
            await Publish(dataSource, authority, [Person("PA999991")]);
            await Publish(dataSource, archive, [Person("PA999991"), Person("PA999992")]);

            Task<Guid> Identity(string source) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key
                """, new { source, key });
            var anchor = await Identity(authority);
            var alias = await Identity(archive);
            Task<Guid> Resolve() => db.QuerySingleAsync<Guid>("SELECT read_model.directory_visible_anchor(@alias)", new { alias });
            Task<int> Links() => db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link");
            Task<(long, long, Guid?)> FirstProof() => db.QuerySingleAsync<(long, long, Guid?)>("""
                SELECT claim_observation_id, decision_observation_id, source_event_id
                FROM knowledge.identity_first_proof WHERE method = 'exact_provider_id'
                """);
            var first = await FirstProof();
            Assert.NotNull(first.Item3);
            Assert.Equal(0, await Links());
            Assert.Equal(alias, await Resolve());
            Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.published_identity WHERE kind = 'person'"));

            var page = await audit.AuditAsync(default, limit: 2);
            Assert.True(page.HasMore);
            Assert.Equal(2, page.Candidates);
            Assert.False((await audit.AuditAsync(default, limit: 2)).HasMore);
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 2
                """));
            Assert.Equal(0, await Links());

            Assert.Equal(1, await Exclude(true));
            Assert.Equal(1, await Links());
            Assert.Equal(anchor, await Resolve());
            Assert.Equal(1, await exclusions.ApplyAsync(false, anchor.ToString(), default));
            Assert.Equal(0, await Links());
            Assert.Equal(1, await exclusions.ApplyAsync(true, anchor.ToString(), default));
            Assert.Equal(1, await Links());
            Assert.Equal(first, await FirstProof());

            await db.ExecuteAsync("UPDATE knowledge.identity_candidate SET state = 'superseded' WHERE method = 'exact_provider_id'");
            Assert.Equal(0, await Links());
            var reconciliation = new IdentityOperations(dataSource);
            Assert.True((await reconciliation.ReconcileAsync(default)).Changed);
            Assert.Equal(1, await Links());
            Assert.False((await reconciliation.ReconcileAsync(default, scheduled: true)).Changed);
            Assert.Equal(first, await FirstProof());
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_reconciliation_run WHERE scheduled <> changed
                """));

            Assert.Equal(1, await Exclude(false));
            await new SnapshotStore(dataSource).WithdrawAsync(archive, "observation", "PA999991", default);
            Assert.Equal(1, await Exclude(true));
            Assert.Equal(0, await Links());
            Assert.Equal(first, await FirstProof());
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_exclusion WHERE restored_at IS NOT NULL AND reason IS NOT NULL
                    AND restoration_reason IS NOT NULL
                """));
        });

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations)
    {
        var day = new DateOnly(2026, 1, 1);
        var document = new ObservationDocument(source, "1", "Test", "Registre", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, day, new string('a', 64));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
