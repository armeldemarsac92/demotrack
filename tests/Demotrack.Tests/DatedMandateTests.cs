using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DatedMandateTests
{
    private static readonly DateOnly Start = new(2025, 1, 8);
    private static readonly DateOnly End = new(2025, 3, 5);

    [PostgreSqlFact]
    public Task LaNominationSigneeSansLectureIaDisparaitAuRetraitDeSonArticle() =>
        WithDatabase(async (dataSource, db) =>
        {
            var article = JorfCabinetAppointmentTests.Appointment();
            var input = JsonSerializer.Serialize(new
            {
                Contract = "document-v1",
                Authorization = "qualification",
                Destination = "qualification",
                article.TextId,
                article.ArticleId,
                article.PublishedOn,
                ArchiveSha256 = new string('b', 64),
                Passages = new[] { article.Title, "Article premier", article.Excerpt },
                Groups = Array.Empty<string>(),
                Aliases = new[] { $"document:{article.ArticleId}", $"document:{article.TextId}" }
            });
            await db.ExecuteAsync("""
                INSERT INTO ingestion.source (key) VALUES ('jorf');
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                    sha256, analysis_input)
                VALUES ('jorf', 'capture', '1', 'JORF', @Title, 'https://example.test/acte', 'Test', now(),
                    repeat('a', 64), CAST(@input AS jsonb))
                """, new { article.Title, input });
            var capture = await db.QuerySingleAsync<DocumentApproval>("""
                SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading WHERE source = 'jorf'
                """);
            var appointment = CabinetMandates.Appointment(article, capture, "decision-1");
            const string proofs = """
                SELECT locator FROM read_model.supported_position WHERE source = 'jorf' AND assertion_kind = 'official_decision'
                """;

            var store = new SnapshotStore(dataSource);
            var document = new ObservationDocument("stock", "1", "JORF", "Stock", "https://example.test/stock",
                "Test", DateTimeOffset.UtcNow, End, new string('b', 64));
            ObservationSnapshot Snapshot(Observation[] items, string version = "2") =>
                new("jorf", document with { Version = version }, items, items.Length, 0, new Dictionary<string, int>());
            var first = await store.AcceptAsync(Snapshot(appointment, "1"), default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(first.BatchId!.Value, "jorf", first.Revision), default);
            Assert.Contains(article.SignatureExcerpt, await db.QuerySingleAsync<string>(proofs));
            Assert.Equal(capture.DocumentId, await db.QuerySingleAsync<long>("""
                SELECT link.document_id FROM read_model.supported_position AS p
                JOIN ingestion.observation_document AS link USING (observation_id) WHERE p.source = 'jorf'
                """));

            var changed = article with { SubjectName = "Camille Robert", Excerpt = article.Excerpt.Replace("ROBIN", "ROBERT") };
            var wrongHolder = CabinetMandates.Appointment(changed, capture, "decision-1");
            var stale = CabinetMandates.Appointment(article, capture with { InputSha256 = new string('0', 64) }, "decision-1");
            Assert.Equal("rejected", (await store.AcceptAsync(Snapshot(wrongHolder), default)).Outcome);
            Assert.Equal("rejected", (await store.AcceptAsync(Snapshot(stale), default)).Outcome);
            Assert.Contains(article.Excerpt, await db.QuerySingleAsync<string>(proofs));

            await store.WithdrawAsync("jorf", "document", article.ArticleId, default);
            Assert.Empty(await db.QueryAsync<string>(proofs));

            Assert.Null((await store.AcceptAsync(Snapshot(appointment), default)).BatchId);
            Assert.Empty(await db.QueryAsync<string>(proofs));
        });

    [PostgreSqlFact]
    public Task LaCorrectionDuTitulairePuisLeRetraitDeLaSignatureRetirentLeSoutien() =>
        WithDatabase(async (dataSource, db) =>
        {
            var article = JorfCabinetAppointmentTests.Appointment();
            var act = CabinetMandates.Appointment(article);
            const string cabinet = "Cabinet de Madame Alix Blanc, alors ministre déléguée chargée de la formation";
            var exercise = CabinetMandates.Exercise("conseillère sociale", cabinet);
            await Publish(dataSource, "act", act);
            await Publish(dataSource, "opinion", Record(Assert.IsType<MandateEvidence>(exercise), cabinet, End));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT same_episode AND claimant_id <> subject_id
                  AND c.xmin = (SELECT events.consumer_receipts.xmin FROM events.consumer_receipts JOIN events.event_journal USING (event_id)
                                WHERE source = 'opinion')
                FROM read_model.mandate_identity JOIN knowledge.identity_candidate AS c
                USING (claim_observation_id, decision_observation_id, claimant_id, subject_id)
                """));

            var corrected = article with
            {
                SubjectName = "Camille Robert",
                Excerpt = article.Excerpt.Replace("ROBIN", "ROBERT", StringComparison.Ordinal)
            };
            await Publish(dataSource, "act", CabinetMandates.Appointment(corrected), 2);
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            await Publish(dataSource, "act", act, 3);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
            var signer = Assert.Single(act.OfType<OrganizationObservation>());
            await new SnapshotStore(dataSource).WithdrawAsync("act", "observation", signer.Evidence.ExternalId, default);
            var repackaged = article with
            {
                Locator = article.Locator["20250102-000000/".Length..],
                AuthorityLocator = article.AuthorityLocator["20250102-000000/".Length..],
                SignatureLocator = article.SignatureLocator["20250102-000000/".Length..]
            };
            await Publish(dataSource, "act", CabinetMandates.Appointment(repackaged), 4);
            await new IdentityProjection(dataSource).RebuildAsync("act", default);
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            Assert.Equal("opinion", await db.QuerySingleAsync<string>("SELECT source FROM read_model.position"));
        });

    [PostgreSqlFact]
    public Task UneFinContrediteLaisseLIdentiteMaisUnHomonymeSuspendLaDecision() =>
        WithDatabase(async (dataSource, db) =>
        {
            var seat = new MandateEvidence(MandateBasis.Register, "regional councillor", ["district-1"]);
            var mention = seat with { Basis = MandateBasis.Exercise };
            await Publish(dataSource, "register", Record(seat, "Conseil", null));
            await Publish(dataSource, "directory", Record(mention, "Assemblée", End));
            Assert.False(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));

            await Publish(dataSource, "directory", Record(mention, "Assemblée", null), 2);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
            await Publish(dataSource, "another", Record(seat, "Conseil", null));
            Assert.Empty(await db.QueryAsync("SELECT * FROM read_model.mandate_identity"));
            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("another", "document", "another", default);
            Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));

            await db.ExecuteAsync("""
                INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                SELECT observation_id, 'observation', 'electoral-notice'
                FROM read_model.projected_identity WHERE source = 'directory' AND kind = 'person'
                """);
            await store.WithdrawAsync("directory", "observation", "electoral-notice", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.mandate_identity"));
            Assert.Equal("register", await db.QuerySingleAsync<string>("SELECT source FROM read_model.position"));
            await db.ExecuteAsync("""
                WITH appendix AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('register', 'appendix', '1', 'Registre', 'Annexe', 'https://example.test/appendix',
                            'Test', now(), repeat('a', 64)) RETURNING id
                )
                INSERT INTO ingestion.observation_document (observation_id, document_id)
                SELECT observation_id, appendix.id FROM read_model.projected_position, appendix WHERE source = 'register'
                """);
            await store.WithdrawAsync("register", "document", "appendix", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.position"));
            await new IdentityProjection(dataSource).RebuildAsync("register", default);
            Assert.Empty(await db.QueryAsync("SELECT FROM read_model.position"));
        });

    [Fact]
    public void LaCiviliteDuSignataireDoitConcorderAvecLeVisa()
    {
        const string office = "ministre du travail";
        var sample = JorfCabinetAppointmentTests.Appointment();
        var act = sample with
        {
            Title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet de la {office}",
            AuthorityExcerpt = $"La {office},",
            Excerpt = $"Mme Camille ROBIN est nommée conseillère sociale au cabinet de la {office}, à compter du 8 janvier 2025."
        };
        var mandate = Assert.Single(CabinetMandates.Appointment(act).OfType<PositionObservation>()).Mandate!;
        var contested = CabinetMandates.Exercise("conseillère sociale", $"Cabinet de Monsieur Alix Blanc, alors {office}");
        Assert.Empty(mandate.Authorities.Intersect(Assert.IsType<MandateEvidence>(contested).Authorities));
    }

    private static Observation[] Record(MandateEvidence evidence, string office, DateOnly? end)
    {
        ObservationEvidence Proof(string key) => new(key, "page 1", "official_record", End, []);
        var cabinet = office.StartsWith("Cabinet", StringComparison.Ordinal);
        return [
            new PersonObservation(Proof("holder"), "p", "Camille", "Robin"),
            new OrganizationObservation(Proof("office"), "o", office, "documented_organization", "public", null, [], []),
            new PositionObservation(Proof("role"), "p", "o", cabinet ? "conseillère sociale" : "Conseillère régionale",
                cabinet ? "ministerial_cabinet" : "elected", end is null ? "observed_current" : "ended", Start, end, evidence)
        ];
    }

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations, int edition = 1)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source + edition)));
        var document = new ObservationDocument(source, edition.ToString(), source, source, $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, End.AddDays(edition), hash);
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
