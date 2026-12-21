using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class IdentityCandidateAuditTests
{
    [PostgreSqlFact]
    public Task AuditResumesAndRevisitsWithdrawnPeopleWithoutConfirmingHomonyms() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(dataSource, "assemblee", [Person(1, isPrimary: true), Person(2, isPrimary: true), Person(3, isPrimary: true)]);
            var first = await new IdentityCandidateAudit(dataSource).AuditAsync(default, limit: 2);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(2, 2, 0, true), first);
            Assert.Equal(2, await db.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.identity_candidate_review"));
            Assert.NotNull(await db.QuerySingleAsync<Guid?>("SELECT last_id FROM knowledge.identity_audit_cursor"));

            var audit = new IdentityCandidateAudit(dataSource);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(1, 1, 0, false),
                await audit.AuditAsync(default, limit: 2));
            Assert.Null(await db.QuerySingleAsync<Guid?>("SELECT last_id FROM knowledge.identity_audit_cursor"));
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 2
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));

            Assert.Equal(0, (await audit.AuditAsync(default, scheduled: true)).Reviewed);
            await new SnapshotStore(dataSource).WithdrawAsync("assemblee", "observation", "PA999991", default);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(3, 2, 0, false), await audit.AuditAsync(default, scheduled: true));
            Assert.Equal(1, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'inactive' AND observation_id IS NULL AND candidates = '[]'::jsonb
                """));
            Assert.Equal(2, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 1
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                CROSS JOIN LATERAL jsonb_array_elements(r.candidates) candidate
                JOIN knowledge.identity i ON i.id = (candidate->>'MemberId')::uuid
                WHERE i.source_entity_id = 'assemblee:person:PA999991'
                """));
            Assert.Equal(new IdentityCandidateAudit.AuditResult(3, 2, 0, false), await audit.AuditAsync(default));
            Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.identity_candidate_review"));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
        });

    [PostgreSqlFact]
    public Task OverflowCountsProvenGroupsAndRetainsOneCurrentWitnessPerTarget() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(dataSource, "assemblee", Enumerable.Range(1, 22).Select(number => Person(number, isPrimary: true)).ToArray());
            await Publish(dataSource, "assemblee-archives", [Person(1, isPrimary: false)]);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
            var audit = new IdentityCandidateAudit(dataSource);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(23, 0, 23, false), await audit.AuditAsync(default));
            Assert.Equal(23, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'overflow' AND jsonb_array_length(candidates) = 21
                """));

            await new SnapshotStore(dataSource).WithdrawAsync("assemblee", "observation", "PA1000012", default);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(23, 22, 0, false), await audit.AuditAsync(default));
            Assert.Equal(22, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 20
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                WHERE EXISTS (
                    SELECT FROM jsonb_array_elements(r.candidates) candidate
                    GROUP BY candidate->>'RepresentativeId' HAVING count(*) > 1
                ) OR EXISTS (
                    SELECT FROM jsonb_array_elements(r.candidates) candidate
                    WHERE NOT EXISTS (
                        SELECT FROM read_model.published_identity p
                        WHERE (p.entity_id, p.observation_id) =
                              ((candidate->>'MemberId')::uuid, (candidate->>'MemberObservationId')::bigint)
                    )
                )
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                JOIN knowledge.identity i ON i.id = r.entity_id
                CROSS JOIN LATERAL jsonb_array_elements(r.candidates) candidate
                JOIN knowledge.identity witness ON witness.id = (candidate->>'MemberId')::uuid
                WHERE i.source_entity_id = 'assemblee:person:PA999991'
                  AND witness.source_entity_id = i.source_entity_id
                """));
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
        });

    private static PersonObservation Person(int number, bool isPrimary)
    {
        var pa = $"PA{999990 + number}";
        return new PersonObservation(
            new ObservationEvidence(pa, "fiche", "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: pa),
            "assemblee:person:" + pa, "Camille", "Exemple", OfficialId: new PersonRegistration("assemblee", pa, isPrimary));
    }

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations)
    {
        var day = new DateOnly(2026, 1, 1);
        var document = new ObservationDocument(source, "1", "Test", "Registre", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, day, DocumentExtraction.Digest(source));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
