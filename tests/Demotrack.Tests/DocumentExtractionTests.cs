using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DocumentExtractionTests
{
    private static readonly string[] Passages = ["Le conseil élit sa présidente.", "La fusion reste à l'étude."];

    [Fact]
    public void IncompleteOutputKeepsOnlyWholeFactsQuotedInTheRightPassage()
    {
        var facts = DocumentExtraction.Read(Response("""
            {"fait":"élection","preuves":[{"passage":1,"citation":"élit sa présidente"}]}
            {"fait":"mauvais repère","preuves":[{"passage":1,"citation":"fusion"}]}
            {"fait":"invention","preuves":[{"passage":2,"citation":"fusion approuvée"}]}
            {"fait":"projet","preuves":[{"passage":2,"citation":"reste à l'étude"}]}
            {"fait":"inachevé"
            """, "incomplete"), Passages);

        Assert.Equal(["élection", "projet"], facts.Select(fact => fact.Statement));
    }

    [Fact]
    public void DocumentPositionDatesRecoverLegacyWireValuesOnlyAtTheirCitedPrecision()
    {
        string[] passages = ["Camille Témoin – notice 2022",
            "Présidente du Conseil du 1er mai 2018 à septembre 2020.", "En 2019, autre information."];
        RawCitation[] proof = [new(1, passages[0]), new(2, passages[1])];
        string Row(int n, object? start, object? end = null) => JsonSerializer.Serialize(new
        {
            n,
            titulaire = "Camille Témoin",
            nature = "exercice",
            fonction = "Présidente",
            organisme = "Conseil",
            debut = start,
            fin = end,
            affirmee = true,
            seule = true,
            preuves = proof
        }, JsonSerializerOptions.Web);

        var legacy = Row(1, "2018-05-01", "septembre 2020");
        var typed = Row(2, new CitedDate("1er mai 2018", "2018-05-01"));
        var undated = Row(3, null);
        var body = Response(string.Join('\n', legacy, typed, undated,
            Row(4, "2018-05"), Row(5, "2020-09-01"), Row(6, "2022"), Row(7, "2019"),
            Row(8, "2018-02-30"), Row(9, new CitedDate("1er mai 2018", "2018-05-02")),
            Row(10, "2018-05-01").Replace("\"fin\":null", "\"debut\":null,\"fin\":null"),
            Row(11, new CitedDate("mai 2018", "2018-05"))));

        var reviews = DocumentExtraction.ReadPositionReviews(body, passages, PositionReviewKind.Document, legacyPositionDates: true);
        Assert.Equal([1, 2, 3], reviews.Select(r => r.N));
        Assert.Equal(new CitedDate("1er mai 2018", "2018-05-01"), reviews[0].Debut);
        Assert.Equal(new CitedDate("septembre 2020", "2020-09"), reviews[0].Fin);
        Assert.Equal(reviews[0].Debut, reviews[1].Debut);
        Assert.Null(reviews[2].Debut);
        Assert.Equal(proof, reviews[0].Preuves);
        Assert.Equal([2, 3], DocumentExtraction.ReadPositionReviews(body, passages, PositionReviewKind.Document).Select(r => r.N));
    }

    [Theory]
    [InlineData("31 février 2020", "février 2020", "2020-02", false)]
    [InlineData("29 février 2019", "février 2019", "2019-02", false)]
    [InlineData("29 février 2019", "2019", "2019", false)]
    [InlineData("lundi 1er février 2020", "1er février 2020", "2020-02-01", false)]
    [InlineData("samedi 29 février 2020", "29 février 2020", "2020-02-29", true)]
    [InlineData("février 2020", "février 2020", "2020-02", true)]
    [InlineData("2020", "2020", "2020", true)]
    public void DocumentPositionDatesCannotRecoverAPartOfAnInvalidCalendarDate(string written, string literal,
        string value, bool valid)
    {
        string[] passages = ["Camille Témoin", $"Présidente du Conseil depuis {written}."];
        string Row(int n, object date) => JsonSerializer.Serialize(new
        {
            n,
            titulaire = passages[0],
            nature = "exercice",
            fonction = "Présidente",
            organisme = "Conseil",
            debut = date,
            fin = (CitedDate?)null,
            affirmee = true,
            seule = true,
            preuves = new[] { new RawCitation(1, passages[0]), new RawCitation(2, passages[1]) }
        }, JsonSerializerOptions.Web);
        var body = Response(string.Join('\n', Row(1, value), Row(2, literal), Row(3, new CitedDate(literal, value))));

        var legacy = DocumentExtraction.ReadPositionReviews(body, passages, PositionReviewKind.Document, legacyPositionDates: true);
        var current = DocumentExtraction.ReadPositionReviews(body, passages, PositionReviewKind.Document);
        Assert.Equal(valid ? [1, 2, 3] : Array.Empty<int>(), legacy.Select(r => r.N!.Value));
        Assert.Equal(valid ? [3] : Array.Empty<int>(), current.Select(r => r.N!.Value));
        Assert.All(legacy, review => Assert.Equal(value, review.Debut?.Valeur));
        Assert.All(current, review => Assert.Equal(value, review.Debut?.Valeur));
    }

    [Fact]
    public void DocumentPositionInvalidDatesKeepAnOpposingReadingFromConfirmingTheOccurrence()
    {
        string[] passages = ["Camille Témoin", "Présidente du Conseil depuis le 14 mars 2024."];
        var date = new CitedDate("14 mars 2024", "2024-03-14");
        var review = new PositionReview("Présidente", "Conseil", date, null, true, true,
            [new(1, passages[0]), new(2, passages[1])], 1, passages[0], "exercice");
        var opposed = review with { Affirmee = false, Debut = date with { Valeur = "2024-03-15" } };
        var body = Response(string.Join('\n', new[] { review, opposed, review with { N = 2 } }
            .Select(r => JsonSerializer.Serialize(r, JsonSerializerOptions.Web))));
        Assert.Equal(2, Assert.Single(DocumentExtraction.ReadPositionReviews(body, passages, PositionReviewKind.Document)).N);
    }

    [Fact]
    public void DocumentPositionInvalidUnicodeIsLocalToOneReading()
    {
        string[] passages = ["Camille Témoin", "Présidente du Conseil."];
        var review = new PositionReview("Présidente", "Conseil", null, null, true, true,
            [new(1, passages[0]), new(2, passages[1])], 1, passages[0], "exercice");
        var json = JsonSerializer.Serialize(review, JsonSerializerOptions.Web);
        var invalid = json.Replace("\"debut\":null", "\"debut\":\"\\uD800\"");
        var sibling = JsonSerializer.Serialize(review with { N = 2 }, JsonSerializerOptions.Web);
        var body = Response(invalid + "\n" + sibling);
        Assert.Equal(2, Assert.Single(DocumentExtraction.ReadPositionReviews(body, passages,
            PositionReviewKind.Document, legacyPositionDates: true)).N);
    }

    [PostgreSqlFact]
    public Task DocumentPositionConversionReplaysTheExactPaidPromptAndUsesANewPromptForNewQuestions() =>
        CheckLegacyReviewAsync(unknown: false);

    [PostgreSqlFact]
    public Task DocumentPositionUnknownChargeBlocksAnotherQuestionEvenAfterWithdrawal() =>
        CheckLegacyReviewAsync(unknown: true);

    private static Task CheckLegacyReviewAsync(bool unknown) =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            string[] passages = ["Camille Témoin", "Présidente du Conseil depuis le 14 mars 2024."];
            const string question = """[{"n":1,"fonction":"Présidente","citations":[{"passage":2,"citation":"Présidente du Conseil depuis le 14 mars 2024."}]}]""";
            string Row(object start) => JsonSerializer.Serialize(new
            {
                n = 1,
                titulaire = "Camille Témoin",
                nature = "exercice",
                fonction = "Présidente",
                organisme = "Conseil",
                debut = start,
                fin = (CitedDate?)null,
                affirmee = true,
                seule = true,
                preuves = new[] { new RawCitation(1, passages[0]), new RawCitation(2, passages[1]) }
            }, JsonSerializerOptions.Web);
            var reply = new Reply { Text = Row("2024-03-14") };
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var approval = await Capture(db, luna, "legacy-position", passages);
            var contentKey = await db.ExecuteScalarAsync<string>("""
                SELECT ingestion.reading_content_key(source, analysis_input)
                FROM ingestion.available_document_reading WHERE id = @DocumentId
                """, approval);

            const string contract = "verified-positions-v1";
            var operation = $"{contract}:{LunaResponses.Model}:{PositionReview.CompatibleDocumentInstructions}";
            var version = ":" + DocumentExtraction.Digest(question);
            var reuseKey = DocumentExtraction.Digest($"{operation}:{contentKey}{version}");
            var key = DocumentExtraction.Digest($"{operation}:{approval.DocumentId}:{approval.Sha256}:{approval.InputSha256}{version}");
            await db.ExecuteAsync("""
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, documentary_generation)
                VALUES ('document-facts', @key, @DocumentId, 1, 6)
                """, new { key, approval.DocumentId });
            var queue = new EnrichmentQueue(source);
            var claim = (await queue.ClaimAsync(DocumentExtraction.Kind, token, key, archivedOnly: false))!;
            var store = new DocumentAnalysisStore(source);
            var payment = await store.BeginAsync(claim,
                new(reuseKey, LunaResponses.Model, contract, "3", "1", approval),
                luna.Prepare(PositionReview.CompatibleDocumentInstructions,
                    JsonSerializer.Serialize(new { passages, fonctions = JsonElement.Parse(question) })), token);
            Assert.Equal(DocumentAnalysisStartKind.BatchPending, payment.Kind);
            var attempt = payment.Attempt!;
            if (unknown)
            {
                await db.ExecuteAsync("UPDATE knowledge.document_analysis_attempt SET status = 'outcome_unknown' WHERE id = @Id", new { attempt.Id });
                await new SnapshotStore(source).WithdrawAsync("minutes", "observation", "legacy-position", token);
                Assert.True(await db.ExecuteScalarAsync<bool>("SELECT payload_redacted_at IS NOT NULL FROM knowledge.document_analysis_attempt"));
                var compatible = await Capture(db, luna, "another-edition", passages);
                var check = await new DocumentExtraction(source, luna).VerifyAsync(compatible, question, PositionReviewKind.Document, () => true, token);
                Assert.Equal(0, reply.Calls);
                Assert.Equal("Unknown", check.Outcome);
                Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
                return;
            }
            Assert.True(await BatchReplies.DrainAsync(source, luna, Minutes));
            claim = (await queue.ClaimAsync(DocumentExtraction.Kind, token, key, archivedOnly: false))!;
            Assert.True(await queue.FinishAsync(claim, "no-anchored-fact", token));
            await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_attempt
                SET anchored_facts = '[]', conversion_generation = 6 WHERE id = @Id
                """, new { attempt.Id });

            var date = new CitedDate("14 mars 2024", "2024-03-14");
            var offline = await new DocumentExtraction(source, null).VerifyAsync(approval, question, PositionReviewKind.Document, () => true, token);
            Assert.Equal("verified", offline.Outcome);
            Assert.Equal(attempt.Id, offline.Attempt);
            Assert.Equal(date, Assert.Single(offline.Witnesses).Debut);
            Assert.Equal(1, reply.Calls);
            Assert.Equal(8, await db.ExecuteScalarAsync<int>("""
                SELECT conversion_generation FROM knowledge.document_analysis_attempt WHERE id = @Id AND prompt_version = '3'
                """, new { attempt.Id }));

            var next = await Capture(db, luna, "new-position", [.. passages, "Autre texte."]);
            reply.Text = Row(date);
            var fresh = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => new DocumentExtraction(source, luna).VerifyAsync(next, question, PositionReviewKind.Document, () => true, token));
            Assert.Equal("verified", fresh.Outcome);
            Assert.Equal(date, Assert.Single(fresh.Witnesses).Debut);
            Assert.Equal(2, reply.Calls);
            Assert.Equal("5", await db.ExecuteScalarAsync<string>("""
                SELECT prompt_version FROM knowledge.document_analysis_attempt WHERE id = @Attempt
                """, new { fresh.Attempt }));
        });

    [PostgreSqlFact]
    public Task PositionRelationReadingsKeepRawJudgmentsAndReuseCompatibleCaptures() =>
        WithDatabase(async (source, db) =>
        {
            const string holder = "Camille Témoin";
            string[] oldPassages = [holder, "Présidente du Conseil de 2018 à 2020."];
            string[] newPassages = [holder, "Le Conseil corrige la date de fin de la présidence."];
            var context = new PositionRelationContext(holder, newPassages,
                [new(1, "Présidente", "Conseil", "2018", "2020", oldPassages)], []);
            var uncertain = new PositionRelationJudgment(1, null, holder, false, "incertitude", [], null, null,
                null, null, null, null, null, null, [], []);
            var invalid = uncertain with { Preuves = [new(2, "Citation inventée")] };
            var reply = new Reply
            {
                Text = string.Join('\n', JsonSerializer.Serialize(uncertain, JsonSerializerOptions.Web),
                JsonSerializer.Serialize(invalid, JsonSerializerOptions.Web), "{\"candidat\":")
            };
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var approval = await Capture(db, luna, "current", newPassages);
            var historical = await Capture(db, luna, "historical", oldPassages);
            var binding = new RelationBinding();
            var extraction = new DocumentExtraction(source, luna);
            var first = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extraction.ComparePositionsAsync(approval, context, [historical], false, () => true, binding, default));
            var second = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extraction.ComparePositionsAsync(approval, context, [historical], true, () => true, binding, default));
            Assert.Equal("verified", first.Outcome);
            Assert.Equal("verified", second.Outcome);
            Assert.False(first.Complete);
            Assert.False(second.Complete);
            Assert.NotNull(first.Attempt);
            Assert.NotNull(second.Attempt);
            Assert.NotEqual(first.Attempt, second.Attempt);
            Assert.Equal(2, reply.Calls);
            Assert.Equal(4, binding.Bound);
            Assert.Equal(["incertitude", "incertitude"], first.Judgments.Select(j => j.Verdict));
            Assert.Equal(invalid.Preuves, first.Judgments[1].Preuves);

            var requests = (await db.QueryAsync<(string Prompt, string Json)>("""
                SELECT prompt_version, request_json FROM knowledge.document_analysis_attempt
                WHERE contract_version = 'position-relations-v1' ORDER BY prompt_version
                """)).ToArray();
            Assert.Equal(["1", "2"], requests.Select(r => r.Prompt));
            foreach (var request in requests)
            {
                using var envelope = JsonDocument.Parse(request.Json);
                Assert.Equal(JsonSerializer.Serialize(context, JsonSerializerOptions.Web), envelope.RootElement.GetProperty("input").GetString());
                Assert.Equal(PositionRelation.Question(request.Prompt == "2").Text, envelope.RootElement.GetProperty("instructions").GetString());
            }

            var offline = new DocumentExtraction(source, null);
            var replay = await offline.ComparePositionsAsync(approval, context, [historical], false, () => true, binding, default);
            Assert.Equal(first.Attempt, replay.Attempt);
            var anotherApproval = await Capture(db, luna, "current-copy", newPassages);
            var anotherHistory = await Capture(db, luna, "historical-copy", oldPassages);
            var reused = await offline.ComparePositionsAsync(anotherApproval, context, [anotherHistory], false, () => true, binding, default);
            Assert.Equal(first.Attempt, reused.Attempt);
            Assert.Equal(5, binding.Bound);
            Assert.Equal(2, reply.Calls);

            var denied = await extraction.ComparePositionsAsync(approval, context with { Passages = [holder, "Passage interdit."] },
                [historical], false, () => true, binding, default);
            Assert.Equal("transfer-pending", denied.Outcome);
            var incorrectHistory = await extraction.ComparePositionsAsync(approval, context, [approval], false, () => true, binding, default);
            Assert.Equal("transfer-pending", incorrectHistory.Outcome);
            binding.Available = false;
            var revoked = await offline.ComparePositionsAsync(approval, context, [historical], false, () => true, binding, default);
            Assert.Equal("withdrawn", revoked.Outcome);
            Assert.Empty(revoked.Judgments);
            Assert.Equal(2, reply.Calls);
        });

    [PostgreSqlFact]
    public Task PositionRelationDispatchRechecksPermissionAfterReservation() =>
        WithDatabase(async (source, db) =>
        {
            string[] past = ["Camille Témoin", "Présidente du Conseil de 2018 à 2020."];
            string[] current = ["Camille Témoin", "Rectification de la fin de la présidence."];
            var context = new PositionRelationContext(current[0], current,
                [new(1, "Présidente", "Conseil", "2018", "2020", past)], []);
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var historical = await Capture(db, luna, "historical", past);
            var approval = await Capture(db, luna, "current", current);
            var binding = new RelationBinding { RevokeOnBind = true };
            var result = await new DocumentExtraction(source, luna).ComparePositionsAsync(approval, context, [historical],
                false, () => true, binding, default);
            Assert.Equal("BatchPending", result.Outcome);
            Assert.True(await BatchReplies.DrainAsync(source, luna, Minutes with { CanSubmit = () => binding.Available }));
            Assert.Equal(1, binding.Bound);
            Assert.Equal(0, reply.Calls);
            Assert.Equal(0m, await db.ExecuteScalarAsync<decimal>("SELECT sum(reserved_usd) FROM knowledge.document_analysis_daily_budget"));
        });

    private sealed class RelationBinding : IAnalysisBinding
    {
        public bool Available { get; set; } = true;
        public bool RevokeOnBind { get; init; }
        public int Bound { get; private set; }

        public Task<bool> IsAvailableAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
            EnrichmentClaim claim, CancellationToken token) => Task.FromResult(Available);

        public Task<bool> BindAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
            EnrichmentClaim claim, Guid attemptId, CancellationToken token)
        {
            Bound++;
            if (RevokeOnBind)
                Available = false;
            return Task.FromResult(true);
        }
    }

    [PostgreSqlFact]
    public Task JointDocumentBindingWithdrawsSharedAnalysisWithoutRetiringIndependentReading() =>
        WithDatabase(async (source, db) =>
        {
            const string holder = "Camille Témoin";
            string[] oldPassages = [holder, "Présidente du Conseil de 2018 à 2020."];
            string[] newPassages = [holder, "Le Conseil corrige la date de fin de la présidence."];
            var context = new PositionRelationContext(holder, newPassages,
                [new(1, "Présidente", "Conseil", "2018", "2020", oldPassages),
                 new(2, "Secrétaire", "Conseil", null, null, oldPassages)], []);
            var judgment = new PositionRelationJudgment(1, null, holder, false, "incertitude", [], null, null,
                null, null, null, null, null, null, [], []);
            var reply = new Reply { Text = JsonSerializer.Serialize(judgment, JsonSerializerOptions.Web) };
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);

            var current = await Capture(db, luna, "current", newPassages);
            var historical = await Capture(db, luna, "historical", oldPassages);
            var firstProof = await JointObservation(db, historical, "first-proof");
            var secondProof = await JointObservation(db, historical, "second-proof");
            var binding = new JointDocumentBinding("minutes", current, [historical, historical], [firstProof, secondProof]);
            var extraction = new DocumentExtraction(source, luna);
            var first = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extraction.ComparePositionsAsync(current, context, [historical, historical], false, () => true,
                binding, default));
            Assert.Equal("verified", first.Outcome);

            var currentCopy = await Capture(db, luna, "current-copy", newPassages);
            var historyCopy = await Capture(db, luna, "historical-copy", oldPassages);
            var copyProof = await JointObservation(db, historyCopy, "copy-proof");
            var copy = new JointDocumentBinding("minutes", currentCopy, [historyCopy, historyCopy], [copyProof, copyProof]);
            var replay = await new DocumentExtraction(source, null).ComparePositionsAsync(currentCopy, context,
                [historyCopy, historyCopy], false, () => true, copy, default);
            Assert.Equal(first.Attempt, replay.Attempt);
            Assert.Equal(1, reply.Calls);
            Assert.Equal(5, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_dependency"));
            var separate = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extraction.ComparePositionsAsync(currentCopy, context, [historyCopy, historyCopy], true,
                () => true, copy, default));
            Assert.Equal("verified", separate.Outcome);
            Assert.NotEqual(first.Attempt, separate.Attempt);

            await using (var tx = await db.BeginTransactionAsync())
            {
                var invalid = new JointDocumentBinding("minutes", current, [historical, historical], [firstProof, copyProof]);
                Assert.False(await invalid.IsAvailableAsync(db, tx, default));
            }
            reply.Text = JsonSerializer.Serialize(new { fait = "Rectification", preuves = new[] { new RawCitation(2, newPassages[1]) } }, JsonSerializerOptions.Web);
            Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extraction.RunAsync(current, default)));

            await new SnapshotStore(source).WithdrawAsync("minutes", "observation", "second-proof-alias", default);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT payload_redacted_at IS NOT NULL AND request_json IS NULL AND response_json IS NULL AND anchored_facts IS NULL
                FROM knowledge.document_analysis_attempt WHERE id = @Attempt
                """, new { first.Attempt }));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_binding
                WHERE attempt_id = @Attempt AND withdrawn_at IS NOT NULL
                """, new { first.Attempt }));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE contract_version = 'raw-facts-v1' AND payload_redacted_at IS NULL AND anchored_facts IS NOT NULL
                """));
            Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
            Assert.Equal("withdrawn", (await extraction.ComparePositionsAsync(currentCopy, context, [historyCopy, historyCopy],
                false, () => true, copy, default)).Outcome);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT payload_redacted_at IS NULL AND anchored_facts IS NOT NULL
                FROM knowledge.document_analysis_attempt WHERE id = @Attempt
                """, new { separate.Attempt }));

            await new SnapshotStore(source).WithdrawAsync("minutes", "document", "current-copy", default);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT payload_redacted_at IS NOT NULL AND request_json IS NULL AND response_json IS NULL AND anchored_facts IS NULL
                FROM knowledge.document_analysis_attempt WHERE id = @Attempt
                """, new { separate.Attempt }));
        });

    [PostgreSqlFact]
    public Task JointDocumentBindingKeepsUncertainReservationAfterHistoricalDocumentWithdrawal() =>
        WithDatabase(async (source, db) =>
        {
            const string holder = "Camille Témoin";
            string[] oldPassages = [holder, "Présidente du Conseil de 2018 à 2020."];
            string[] newPassages = [holder, "Le Conseil corrige la date de fin de la présidence."];
            var context = new PositionRelationContext(holder, newPassages,
                [new(1, "Présidente", "Conseil", "2018", "2020", oldPassages)], []);
            var reply = new Reply { BeforeReply = () => throw new HttpRequestException("test") };
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var current = await Capture(db, luna, "current", newPassages);
            var historical = await Capture(db, luna, "historical", oldPassages);
            var proof = await JointObservation(db, historical, "proof");
            var extraction = new DocumentExtraction(source, luna);
            var binding = new JointDocumentBinding("minutes", current, [historical], [proof]);
            var pending = await extraction.ComparePositionsAsync(current, context, [historical], false, () => true, binding, default);
            Assert.Equal("BatchPending", pending.Outcome);
            var batches = new DocumentBatches(source, luna, new[] { Minutes }.ToDictionary(s => s.Source), null);
            await batches.ProcessAsync(default);
            await batches.ProcessAsync(default);
            Assert.Equal("creating", await db.ExecuteScalarAsync<string>("SELECT phase FROM knowledge.document_analysis_remote_batch"));
            await new SnapshotStore(source).WithdrawAsync("minutes", "document", "historical", default);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT status = 'submission_started' AND payload_redacted_at IS NOT NULL AND request_json IS NULL
                FROM knowledge.document_analysis_attempt
                """));
            var copy = await Capture(db, luna, "current-copy", newPassages);
            var historyCopy = await Capture(db, luna, "historical-copy", oldPassages);
            var copyProof = await JointObservation(db, historyCopy, "copy-proof");
            var blocked = await extraction.ComparePositionsAsync(copy, context, [historyCopy], false, () => true,
                new JointDocumentBinding("minutes", copy, [historyCopy], [copyProof]), default);
            Assert.Equal("Unknown", blocked.Outcome);
            Assert.Equal(1, reply.Calls);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT reserved_usd > 0 FROM knowledge.document_analysis_daily_budget"));
        });

    private static async Task<long> JointObservation(Npgsql.NpgsqlConnection db, DocumentApproval capture, string key)
    {
        await db.ExecuteAsync("""
            WITH revision AS (UPDATE ingestion.source SET revision = revision + 1 WHERE key = 'minutes' RETURNING revision)
            INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected)
            SELECT gen_random_uuid(), 'minutes', revision, @DocumentId, 1, 1, 0 FROM revision
            ON CONFLICT (document_id, contract_version) DO NOTHING
            """, capture);
        var id = await db.ExecuteScalarAsync<long>("""
            INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                assertion_kind, visibility, document_references)
            SELECT id, @key, @key, 'position', @key, 'official_record', 'public', '{}'
            FROM ingestion.batch WHERE document_id = @DocumentId
            RETURNING id
            """, new { capture.DocumentId, key });
        await db.ExecuteAsync("""
            INSERT INTO ingestion.observation_document (observation_id, document_id) VALUES (@id, @DocumentId);
            INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
            VALUES (@id, 'observation', @key || '-alias')
            """, new { id, capture.DocumentId, key });
        return id;
    }

    [Fact]
    public void AppointmentUsesOnlyTheUniqueExplicitSupportForAllItsComponents()
    {
        RawCitation[] complete = [new(2, "Sont nommés membres :"), new(3, "auprès du bureau :"),
            new(4, "Alix Exemple, chargée des archives.")];
        RawFact[] raw = [new("Composition", [complete[0]]), new("Nomination", complete),
            new("Autre nomination", [complete[0], new(5, "auprès du conseil :"), complete[2]])];
        var proposed = new NormalizedFact(1, "nomination", "affirme", "Alix Exemple", Appuis: [1, 2, 3],
            Qualite: "membres", Portee: "auprès du bureau", Objet: "chargée des archives");

        Assert.Equal(2, Read(proposed, raw).N);
        Assert.Null(Read(proposed with { Appuis = [3] }, raw).Titulaire);
        Assert.Null(Read(proposed, [raw[0], raw[1], raw[1]]).Titulaire);
        Assert.Equal(3, Read(proposed with { N = 3 }, raw).N);

        static NormalizedFact Read(NormalizedFact fact, RawFact[] input)
        {
            var body = Response(JsonSerializer.Serialize(fact, JsonSerializerOptions.Web));
            return Assert.Single(DocumentNormalization.Check(DocumentExtraction.Proposals(body, input), input));
        }
    }

    [Fact]
    public void AppointmentNormalizationKeepsOnlyCitedTitleComponents()
    {
        RawFact[] raw =
        [
            new("Nominations", [new(1, "Sont nommés directeurs délégués :")]),
            new("Tutelle", [new(2, "auprès de la commission,")]),
            new("Nomination", [new(3, "Camille Exemple, chargée des archives.")]),
            new("Autre nomination", [new(4, "Alix Exemple, chargée des collections.")])
        ];
        var proposed = new NormalizedFact(3, "nomination", "affirme", "Camille Exemple",
            "directrice déléguée auprès de la commission, chargée des archives", Appuis: [1, 2],
            Qualite: "directeurs délégués", Portee: "auprès de la commission", Objet: "chargée des archives");
        var fact = Assert.Single(DocumentNormalization.Check([proposed], raw));
        Assert.Equal(proposed with { Fonction = null, Appuis = fact.Appuis }, fact);
        Assert.Equal([1, 2], fact.Appuis!);

        var unrelated = proposed with
        {
            Appuis = [1, 2, 4],
            Qualite = "directrices",
            Portee = "sans tutelle",
            Objet = "chargée des collections"
        };
        var unsupported = Assert.Single(DocumentNormalization.Check([unrelated], raw));
        Assert.Null(unsupported.Qualite);
        Assert.Null(unsupported.Portee);
        Assert.Null(unsupported.Objet);
        Assert.Equal("affirme", unsupported.Modalite);

        var other = Assert.Single(DocumentNormalization.Check([proposed with { Nature = "exercice" }], raw));
        var json = JsonSerializer.SerializeToElement(other, JsonSerializerOptions.Web);
        Assert.False(json.TryGetProperty("qualite", out _));
        Assert.False(json.TryGetProperty("portee", out _));
        Assert.False(json.TryGetProperty("objet", out _));
    }

    [Fact]
    public void AppointmentKeepsItsOwnEvidenceWhenOnlyTheDatePointsToTheWrongPassage()
    {
        const string holder = "Lison Nomfictive";
        const string role = "ministre des plans";
        string[] passages = ["Composition", $"Mme {holder} est nommée {role}.", "Article 2", "Effet le 5 novembre 2026."];
        RawCitation clause = new(2, passages[1]);
        var review = new DecisionReview(holder, "confirmed", [clause, new(3, passages[3])], 2,
            Objet: role, Fonction: role, Date: new("5 novembre 2026", "2026-11-05"));
        DecisionReview[] Read(DecisionReview answer) => DocumentExtraction.ReadDecisions(
            Response(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web)), passages, holder, 2, appointment: true);

        var kept = Assert.Single(Read(review));
        Assert.Null(kept.Date);
        Assert.Equal([clause], kept.Preuves);
        var shortQuote = review with { Preuves = [clause, new(2, "5 novembre 2026")] };
        Assert.Equal([clause], Assert.Single(Read(shortQuote)).Preuves);
        var condition = review with { Exceptions = ["Effet le 5 novembre 2026."] };
        Assert.Empty(Read(condition));
        Assert.Empty(Read(review with { Preuves = [new(3, passages[1]), new(4, passages[3])] }));
    }

    [Fact]
    public void DecisionReviewKeepsOpposingCitedVerdictsAndDiscardsAnUnsupportedEffectiveDate()
    {
        const string holder = "Camille Témoin";
        string[] passages =
        [
            "Délégation de signature pour les ordres de paiement.",
            "Camille Témoin à compter du 15 mars 2024.",
            "En cas d’absence du chef, à l’exclusion des dépenses exceptionnelles, conformément à l’article 2.",
            "Un rectificatif retire expressément cette délégation à Camille Témoin."
        ];
        var confirmed = new DecisionReview(holder, "confirmed", [new(1, passages[0]), new(2, passages[1]), new(3, passages[2])], 2,
            Objet: "Délégation de signature", Portee: "En cas d’absence du chef",
            Exceptions: ["à l’exclusion des dépenses exceptionnelles"], Date: new("15 mars 2024", "2024-03-16"),
            References: ["l’article 2"]);
        var contradicted = new DecisionReview(holder, "contradicted", [new(2, passages[1]), new(4, passages[3])], 2,
            Negation: "retire expressément cette délégation à Camille Témoin");
        var response = Response(string.Join('\n', new[] { confirmed, contradicted }
            .Select(r => JsonSerializer.Serialize(r, JsonSerializerOptions.Web))), "incomplete");

        var reviews = DocumentExtraction.ReadDecisions(response, passages, holder, 2);

        Assert.Equal(["confirmed", "contradicted"], reviews.Select(r => r.Verdict));
        Assert.Equal(confirmed.Preuves, reviews[0].Preuves);
        Assert.Equal(confirmed.Portee, reviews[0].Portee);
        Assert.Equal(confirmed.Exceptions, reviews[0].Exceptions);
        Assert.Equal(confirmed.References, reviews[0].References);
        Assert.Null(reviews[0].Date);
        Assert.Equal(new CitedDate("15 mars 2024", "2024-03-15"),
            (confirmed with { Date = new("15 mars 2024", "2024-03-15") }).CheckedDate());
        Assert.Equal("2024-03-15", (confirmed with { Date = new(passages[1], "2024-03-15") }).CheckedDate()?.Valeur);
    }

    [Fact]
    public void DecisionReviewRejectsTheWrongOccurrenceAndKeepsAnAbstention()
    {
        const string holder = "Camille Témoin";
        string[] passages =
        [
            "Camille Témoin reçoit délégation.",
            "Camille Témoin est mentionnée. Alix Exemple reçoit délégation."
        ];
        var confirmed = new DecisionReview(holder, "confirmed", [new(1, passages[0])], 1, Objet: "reçoit délégation");
        var uncertain = new DecisionReview(holder, "unknown", [], 2);

        Assert.True(confirmed.Anchored(passages, holder, 1));
        Assert.False(confirmed.Anchored(passages, holder, 2));
        Assert.False((confirmed with { Passage = 2 }).Anchored(passages, holder, 2));
        Assert.False((confirmed with { Preuves = [new(2, passages[0])] }).Anchored(passages, holder, 1));
        Assert.False((confirmed with { Portee = "sans conditions" }).Anchored(passages, holder, 1));
        Assert.False(confirmed.Anchored(passages, "Alix Exemple", 1));
        Assert.True(uncertain.Anchored(passages, holder, 2));
    }

    [Fact]
    public void DecisionReviewRequestIdentifiesTheExactProposalAndCapture()
    {
        var capture = new DocumentApproval(1, "document", "original");
        const string holder = "Camille Témoin";
        const string nature = "delegation_signature";
        var request = DocumentExtraction.ReviewRequest(capture, nature, holder, 2);

        Assert.Equal(request, DocumentExtraction.ReviewRequest(capture, nature, holder, 2));
        Assert.NotEqual(request, DocumentExtraction.ReviewRequest(capture, "nomination", holder, 2));
        Assert.NotEqual(request, DocumentExtraction.ReviewRequest(capture, nature, "Alix Exemple", 2));
        Assert.NotEqual(request, DocumentExtraction.ReviewRequest(capture, nature, holder, 1));
        Assert.NotEqual(request, DocumentExtraction.ReviewRequest(capture with { InputSha256 = "corrected" }, nature, holder, 2));
    }

    [Fact]
    public void DocumentTimingRequiresOneCompleteAnswerWithEveryDispositionQuotedInFull()
    {
        string[] passages = ["Arrêté du 15 mars 2024", "La commission est composée comme suit.\nDeux membres sont désignés.",
            "La commission adresse un rapport au ministre."];
        RawCitation[] citations = [new(2, passages[1]), new(3, passages[2])];
        var silent = new TimingReview("sans_mention", citations);
        string Answer(TimingReview review) => JsonSerializer.Serialize(review, JsonSerializerOptions.Web);
        TimingReview[] Read(TimingReview review) => DocumentExtraction.ReadTiming(Response(Answer(review)), passages);

        Assert.Equal(citations, Assert.Single(Read(silent)).Preuves);
        Assert.Single(Read(silent with { Preuves = [new(1, passages[0]), .. citations] }));
        Assert.Empty(Read(silent with { Preuves = [new(1, "15 mars 2024"), .. citations] }));
        Assert.Empty(Read(silent with { Preuves = [citations[0]] }));
        Assert.Empty(Read(silent with { Preuves = [new(2, "Deux membres sont désignés."), citations[1]] }));
        Assert.Empty(Read(silent with { Preuves = [.. citations, citations[0]] }));
        Assert.Empty(Read(silent with { Verdict = "incertain" }));
        var mentioned = silent with { Verdict = "mention" };
        Assert.Equal("mention", Assert.Single(Read(mentioned)).Verdict);
        Assert.Empty(DocumentExtraction.ReadTiming(Response(Answer(silent) + "\n" + Answer(mentioned)), passages));
        Assert.Empty(DocumentExtraction.ReadTiming(Response(Answer(silent), "incomplete"), passages));
    }

    [PostgreSqlFact]
    public Task WholeActTimingRequiresEveryArticleAndSurvivesOnlyWithItsPublicProofs() => CheckWholeActTiming(ActCase.Withdrawal);

    [PostgreSqlFact]
    public Task WholeActTimingIsRecheckedWhenTheExecutionArticleChanges() => CheckWholeActTiming(ActCase.ChangedArticle);

    [PostgreSqlFact]
    public Task WholeActTimingIsRecheckedWhenTheArticleRegisterChanges() => CheckWholeActTiming(ActCase.ShorterRegister);

    [PostgreSqlFact]
    public Task WholeActTimingDoesNotAssertSilenceWhenAnotherArticleMentionsEffectiveness() => CheckWholeActTiming(ActCase.Mention);

    [PostgreSqlFact]
    public Task WholeActTimingIsSuspendedWhenADailyAddsAnArticleWithoutItsBody() => CheckWholeActTiming(ActCase.NewArticle);

    [PostgreSqlFact]
    public Task WholeActTimingAbstentionClosesTheSelectedExecutionArticle() => CheckWholeActTiming(ActCase.Abstention);

    [PostgreSqlFact]
    public Task WholeActTimingDoesNotRetryAPermanentRawRejection() => CheckWholeActTiming(ActCase.Rejection);

    [PostgreSqlFact]
    public Task WholeActTimingRejectionKeepsTheSelectedSiblingsWithoutProvingSilence() => CheckWholeActTiming(ActCase.TimingRejection);

    [PostgreSqlFact]
    public Task WholeActTimingCannotReuseSilenceAcrossADissentingReview() => CheckWholeActTiming(ActCase.NewReview);

    [PostgreSqlFact]
    public Task WholeActTimingRequiresIndependentAgreementOnRelativeEffect() => CheckWholeActTiming(ActCase.RelativeEffect);

    [PostgreSqlFact]
    public Task WholeActTimingWithdrawalOfOnlyTheCheckLeavesTheAppointment() => CheckWholeActTiming(ActCase.CheckWithdrawn);

    [PostgreSqlFact]
    public Task WholeActTimingRechecksTheFirstGrantAfterReviewingTheLastArticle() => CheckWholeActTiming(ActCase.GrantRevoked);

    [PostgreSqlFact]
    public Task WholeActTimingCannotSubstituteAnOlderEditionAfterWithdrawal() => CheckWholeActTiming(ActCase.OlderEdition);

    [Fact]
    public void AnOrderFromAnotherProducerRequiresTwoReadingsOfEverySectionInOneEdition()
    {
        SectionTiming Answer(string section, long document, string question) =>
            new(section, document, Guid.NewGuid(), Guid.NewGuid(), DecisionReview.Question(question).Generation,
                "sans_mention", "qualification", "test");
        string[] register = ["clause", "annexe"];
        SectionTiming[] readings = [Answer("clause", 1, "temporalite"), Answer("clause", 1, "controle-temporalite"),
            Answer("annexe", 2, "temporalite"), Answer("annexe", 2, "controle-temporalite")];
        Assert.Equal(register, DocumentTiming.ConfirmAbsence(register, readings)?.Sections);
        Assert.Null(DocumentTiming.ConfirmAbsence(register, readings[..3]));
        Assert.Null(DocumentTiming.ConfirmAbsence(register, [.. readings[..3], readings[3] with { Document = 3 }]));
        Assert.Null(DocumentTiming.ConfirmAbsence(register, [.. readings[..3], readings[3] with { Verdict = "mention" }]));
    }

    private enum ActCase { RelativeEffect, GrantRevoked, OlderEdition, CheckWithdrawn, Withdrawal, ChangedArticle, ShorterRegister, Mention, NewArticle, Abstention, Rejection, TimingRejection, NewReview }

    private static Task CheckWholeActTiming(ActCase scenario) =>
        WithDatabase(async (source, db) =>
        {
            var mention = scenario is ActCase.Mention or ActCase.RelativeEffect;
            var (clients, filename) = JorfRemovalManifestTests.GovernmentTimingStock(mention: scenario == ActCase.Mention,
                relative: scenario == ActCase.RelativeEffect);
            var connector = new JorfConnector(clients, TimeProvider.System);
            var snapshot = await connector.ReadStockAsync(filename, recent: false, default,
                new HashSet<string> { "JORFARTI000000000001", "JORFARTI000000000004" });
            var act = Assert.Single(snapshot.Acts);
            var articles = Assert.IsAssignableFrom<IReadOnlyList<JorfArticleScope>>(act.Readings);
            Assert.Equal(2, articles.Count);
            var reply = new Reply { Refusal = HttpStatusCode.BadRequest };
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            config["Canonical:DocumentAnalysis:Region"] = "Global";
            config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            for (var i = 0; i < articles.Count; i++)
            {
                var grant = JorfStock.Authorizations + ":" + i + ":";
                config[grant + "Id"] = articles[i].ArticleId;
                config[grant + "Sha256"] = snapshot.Document.Sha256;
                config[grant + "Destination"] = luna.Destination;
                config[grant + "Reference"] = "qualification";
                config[grant + "MayPublish"] = "true";
                config[grant + "MayUpload"] = "true";
                if (i == 1 && scenario == ActCase.Rejection)
                {
                    reply.RejectAt = 4;
                    continue;
                }
                reply.Answers.Enqueue("{}"); // No anchored nominative proposal.
                if (i == 1 && scenario == ActCase.TimingRejection)
                {
                    reply.RejectAt = 5;
                    continue;
                }
                var verdict = i == 0 ? "sans_mention" : scenario switch
                {
                    ActCase.Mention => "mention",
                    ActCase.Abstention => "incertain",
                    _ => "sans_mention"
                };
                var citations = articles[i].Segments!.Select((line, at) => new RawCitation(at + 2, line)).ToArray();
                reply.Answers.Enqueue(JsonSerializer.Serialize(new TimingReview(verdict, citations), JsonSerializerOptions.Web));
                if (verdict != "incertain")
                {
                    var second = i == 1 && scenario == ActCase.RelativeEffect ? "mention" : verdict;
                    reply.Answers.Enqueue(JsonSerializer.Serialize(new TimingReview(second, citations), JsonSerializerOptions.Web));
                }
            }
            var stock = new JorfStock(source, connector, new JorfCatalogueReader(clients), config, new DocumentExtraction(source, luna));
            var native = await stock.ImportSnapshotAsync(snapshot with { Acts = [act with { Readings = [articles[0]] }] }, default);
            Assert.Equal("accepted", native.Outcome);
            var projection = new IdentityProjection(source);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(native.BatchId!.Value, "jorf", native.Revision), default);
            var batches = JorfReading.BatchSource(source, config);
            var extraction = new DocumentExtraction(source, luna);
            async Task CompleteReadings()
            {
                do
                {
                    if (await batches.Resume(extraction, default) is { Outcome: "accepted", BatchId: { } id } update)
                        await projection.ProjectAsync(ObservationBatchAccepted.Create(id, "jorf", update.Revision), default);
                } while (await BatchReplies.DrainAsync(source, luna, batches));
            }
            await CompleteReadings();
            var observation = await db.QuerySingleAsync<long>("SELECT observation_id FROM read_model.jorf_decision");
            Task<string[]?> Silence() => db.ExecuteScalarAsync<string[]?>("SELECT ingestion.silent_act_articles(@observation)", new { observation });
            Assert.Null(await Silence());
            if (scenario == ActCase.GrantRevoked)
                reply.BeforeReply = () =>
                {
                    if (reply.Calls == 6)
                        config[$"{JorfStock.Authorizations}:0:MayPublish"] = "false";
                    return Task.CompletedTask;
                };

            var selection = (native.BatchId!.Value, new[] { articles[1].ArticleId });
            var sibling = snapshot with { Acts = [act with { Readings = [articles[1]] }] };
            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(sibling, default, selection)).Outcome);
            await CompleteReadings();
            if (scenario is ActCase.Abstention or ActCase.Rejection or ActCase.TimingRejection or ActCase.GrantRevoked)
            {
                Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                    SELECT count(*) FROM knowledge.enrichment_request
                    WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL
                    """));
                Assert.Null(await Silence());
                Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));
                return;
            }
            Assert.Equal(mention ? null : act.CompleteArticleIds, await Silence());
            var subject = await db.QuerySingleAsync<Guid>("SELECT subject_id FROM read_model.jorf_decision");
            var page = await DecisionReads.PageAsync(source, subject, 0, 10, default);
            var result = JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web).GetProperty("items")[0];
            if (mention)
            {
                Assert.False(result.TryGetProperty("silentActArticles", out _));
                Assert.False(result.TryGetProperty("timingEvidence", out _));
            }
            else
            {
                Assert.Equal(act.CompleteArticleIds, result.GetProperty("silentActArticles").Deserialize<string[]>());
                var timing = result.GetProperty("timingEvidence");
                Assert.Equal(snapshot.Document.Sha256, timing.GetProperty("sha256").GetString());
                Assert.Equal("corroborated", timing.GetProperty("origin").GetString());
                var sections = timing.GetProperty("sections").EnumerateArray().ToArray();
                Assert.Equal(act.CompleteArticleIds, sections.Select(section => section.GetProperty("id").GetString()));
                foreach (var section in sections)
                {
                    var article = articles.Single(a => a.ArticleId == section.GetProperty("id").GetString());
                    Assert.Equal(article.Path, section.GetProperty("locator").GetString());
                    Assert.EndsWith(article.ArticleId, section.GetProperty("recordUrl").GetString());
                    Assert.NotEqual(section.GetProperty("reading").GetGuid(), section.GetProperty("verification").GetGuid());
                    Assert.Equal(article.Segments, section.GetProperty("citations").EnumerateArray()
                        .Select(line => line.GetProperty("citation").GetString()));
                }
                await using var tx = await db.BeginTransactionAsync();
                var profile = Assert.Single(await DecisionReads.ProfileAsync(db, tx, [subject], default));
                Assert.Equal(timing.GetRawText(), JsonSerializer.SerializeToElement(profile, JsonSerializerOptions.Web)
                    .GetProperty("timingEvidence").GetRawText());
                await tx.CommitAsync();
            }
            Assert.Equal(JsonValueKind.Null, result.GetProperty("effectiveOn").ValueKind);
            Assert.Equal(6, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.enrichment_request
                WHERE kind = 'document-admission' AND outcome = 'admitted' AND admission_event_id IS NOT NULL
                """));
            if (mention)
                return;
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(act.CompleteArticleIds, await Silence());
            string? effective = await db.QuerySingleAsync<string?>("SELECT effective_on::text FROM read_model.jorf_decision");
            Assert.Null(effective);

            var offline = new JorfStock(source, connector, new JorfCatalogueReader(clients), config, new DocumentExtraction(source, null));
            Assert.Equal("unchanged", (await offline.ImportSnapshotAsync(sibling, default, selection)).Outcome);
            Assert.Equal(act.CompleteArticleIds, await Silence());
            Assert.Equal(6, reply.Calls);
            if (scenario is ActCase.NewReview or ActCase.OlderEdition)
            {
                var (nextClients, edition) = JorfRemovalManifestTests.GovernmentTimingStock(later: true, samePassages: true);
                var next = await new JorfConnector(nextClients, TimeProvider.System).ReadStockAsync(edition, recent: false, default,
                    articles.Select(article => article.ArticleId).ToHashSet());
                for (var i = 0; i < articles.Count; i++)
                {
                    config[$"{JorfStock.Authorizations}:{i}:Reference"] = "qualification-nouvelle";
                    config[$"{JorfStock.Authorizations}:{i}:Sha256"] = next.Document.Sha256;
                }
                reply.AnswerFromInput = question =>
                {
                    if (question.ValueKind == JsonValueKind.Array)
                        return "{}";
                    var lines = question.GetProperty("passages").EnumerateArray().Skip(1).Select(p => p.GetString());
                    var article = articles.Single(a => a.Segments!.SequenceEqual(lines));
                    var mentionInReview = article == articles[1] && scenario == ActCase.NewReview;
                    return JsonSerializer.Serialize(new TimingReview(mentionInReview ? "mention" : "sans_mention",
                        article.Segments!.Select((line, at) => new RawCitation(at + 2, line)).ToArray()), JsonSerializerOptions.Web);
                };
                var change = await stock.ImportSnapshotAsync(next, default);
                Assert.Equal("accepted", change.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(change.BatchId!.Value, "jorf", change.Revision), default);
                await CompleteReadings();
                Assert.Equal(12, reply.Calls);
                if (scenario == ActCase.OlderEdition)
                {
                    observation = await db.QuerySingleAsync<long>("SELECT observation_id FROM ingestion.nominal_decision_observation WHERE batch_id = @BatchId",
                        new { change.BatchId });
                    Assert.Equal(act.CompleteArticleIds, await Silence());
                    Assert.Equal(1, await db.ExecuteAsync("""
                        UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
                        WHERE binding_id = (SELECT checks[2] FROM knowledge.document_timing WHERE batch_id = @BatchId)
                        """, new { change.BatchId }));
                }
            }
            else if (scenario == ActCase.CheckWithdrawn)
            {
                Assert.Equal(1, await db.ExecuteAsync("""
                    UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp()
                    WHERE binding_id = (SELECT checks[2] FROM knowledge.document_timing)
                    """));
                Assert.Null(await Silence());
                await offline.ImportSnapshotAsync(sibling, default, selection);
            }
            else if (scenario != ActCase.Withdrawal)
            {
                var (updatedClients, updatedName) = JorfRemovalManifestTests.GovernmentTimingStock(later: true, omit: scenario == ActCase.ShorterRegister);
                var updated = scenario == ActCase.NewArticle
                    ? await JorfRemovalManifestTests.IncompleteDailyAct()
                    : await new JorfConnector(updatedClients, TimeProvider.System).ReadStockAsync(updatedName, recent: false, default);
                var change = await JorfStock.AcceptAsync(source, updated, default);
                Assert.Equal("accepted", change.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(change.BatchId!.Value, "jorf", change.Revision), default);
            }
            else
                await new SnapshotStore(source).WithdrawAsync("jorf", "document", articles[1].ArticleId, default);
            Assert.Null(await Silence());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(DISTINCT external_id) FROM read_model.jorf_decision"));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Null(await Silence());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(DISTINCT external_id) FROM read_model.jorf_decision"));
            var rebuilt = await DecisionReads.PageAsync(source, subject, 0, 10, default);
            Assert.False(JsonSerializer.SerializeToElement(rebuilt, JsonSerializerOptions.Web)
                .GetProperty("items")[0].TryGetProperty("timingEvidence", out _));
        });

    [PostgreSqlFact]
    public Task CorporateAppointmentBindsTheExactNoticeAndRetainsOnlyItsCitedDate() =>
        WithDatabase(async (source, db) =>
        {
            const string appointment = "Nomination à la présidence de Camille Témoin avec prise d’effet le 15 mars 2024.";
            const string departed = "Président: Dominique Exemple (partant).";
            const string ended = "La gérance de Morgan Fictif a cessé.";
            const string mentioned = "Directeur : Alix Exemple, modification le 12 mars 2024.";
            const string text = appointment + " " + departed + " " + ended + " " + mentioned;
            const string siren = "123456782";
            var company = new BodaccCompany("pm", "Atelier de test", null, new(siren), "Société anonyme", text,
                JsonSerializer.SerializeToElement(new { }));
            var notice = new BodaccNotice("B202400021234", new DateOnly(2024, 4, 2), "annonce", "modification",
                [siren], JsonSerializer.Serialize(new BodaccPeople(company)), null);
            var reply = new Reply();
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(source);
            builder.Services.AddSingleton(new DocumentExtraction(source, luna));
            const string grant = BodaccAdministration.Authorizations + ":0:";
            builder.Configuration["Canonical:DocumentAnalysis:Region"] = "Global";
            builder.Configuration["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            builder.Configuration[grant + "Reference"] = "qualification";
            builder.Configuration[grant + "MayUpload"] = "true";
            builder.Configuration[grant + "Id"] = notice.Id;
            builder.Configuration[grant + "Sha256"] = BodaccAdministration.Fingerprint(notice);
            builder.Configuration[grant + "Destination"] = luna.Destination;
            await using var app = builder.Build();
            var token = CancellationToken.None;
            var raw = new RawFact[] { new("Nomination", [new(1, appointment)]), new("Exercice", [new(1, "Président: Dominique Exemple")]),
                new("Cessation", [new(1, ended)]), new("Modification", [new(1, mentioned)]) };
            var date = new CitedDate("15 mars 2024", "2024-03-15");
            var modification = new CitedDate("12 mars 2024", "2024-03-12");
            var role = new NormalizedFact(1, "nomination", "affirme", "Camille Témoin", "présidence", Date: date);
            var current = new NormalizedFact(2, "exercice", "affirme", "Dominique Exemple", "Président");
            var departure = new NormalizedFact(3, "fin_fonctions", "affirme", "Morgan Fictif", "gérance");
            reply.Answers.Enqueue(string.Join('\n', raw.Select(item => JsonSerializer.Serialize(item))));
            reply.Answers.Enqueue(string.Join('\n', new[] { role, current, departure }.Select(item => JsonSerializer.Serialize(item, JsonSerializerOptions.Web))) +
                "\n" + JsonSerializer.Serialize(new { n = 4, nature = "exercice", modalite = "affirme", titulaire = "Alix Exemple", fonction = "Directeur", modification }, JsonSerializerOptions.Web) +
                "\n" + JsonSerializer.Serialize(new NormalizedFact(4, "exercice", "affirme", "Alix Exemple", "Directeur", Date: modification), JsonSerializerOptions.Web));
            string Witness(int n, string titulaire, string fonction, string nature, string citation, CitedDate? effective = null, CitedDate? changed = null) =>
                JsonSerializer.Serialize(new
                {
                    n,
                    titulaire,
                    fonction,
                    nature,
                    date = effective,
                    modification = changed,
                    organisme = (string?)null,
                    debut = (CitedDate?)null,
                    fin = (CitedDate?)null,
                    affirmee = true,
                    seule = true,
                    preuves = new[] { new RawCitation(1, citation) }
                }, JsonSerializerOptions.Web);
            reply.Answers.Enqueue(string.Join('\n', Witness(1, "Camille Témoin", "présidence", "nomination", appointment, date),
                Witness(2, "Dominique Exemple", "Président", "fin_fonctions", departed),
                Witness(3, "Morgan Fictif", "gérance", "fin_fonctions", ended), Witness(4, "Alix Exemple", "Directeur", "exercice", mentioned, changed: modification),
                Witness(5, "Alix Exemple", "Directeur", "exercice", mentioned, changed: modification)));

            Assert.Empty(await Read(notice with { PublishedAt = new DateOnly(2024, 4, 3) }));
            Assert.Equal(0, reply.Calls);
            builder.Configuration[grant + "MayUpload"] = "false";
            var offlineImport = new BodaccAdministration.Readings(app.Services);
            Assert.Empty(await offlineImport.ReadAsync(notice, company, token));
            Assert.True(offlineImport.Pending);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            builder.Configuration[grant + "MayUpload"] = "true";
            var assessments = new BodaccAdministration.Readings(app.Services);
            Assert.Empty(await assessments.ReadAsync(notice, company, token));
            Assert.True(assessments.Pending);
            var batches = BodaccAdministration.BatchSource(source, app.Configuration);
            var worker = app.Services.GetRequiredService<DocumentExtraction>();
            while (await BatchReplies.DrainAsync(source, luna, batches))
                await batches.Resume(worker, token);
            Assert.Equal(3, reply.Calls);
            var followUp = new BodaccAdministration.Readings(app.Services);
            var facts = await followUp.ReadAsync(notice, company, token);
            Assert.False(followUp.Pending);
            Assert.Equal(3, reply.Calls);
            Assert.Equal(3, facts.Length);
            var fact = Assert.Single(facts, f => f.Status == "appointment");
            Assert.Equal(new DateOnly(2024, 3, 15), fact.EffectiveDate);
            Assert.Null(fact.EndDate);
            Assert.Equal("Morgan Fictif", Assert.Single(facts, f => f.Status == "departure").Holder);
            Assert.Equal(new DateOnly(2024, 3, 12), Assert.Single(facts, f => f.Status == "mentioned").ModificationDate);
            Assert.Equal(fact.ReadingAttemptId, Assert.Single(await Read(notice), f => f.Status == "appointment").ReadingAttemptId);
            Assert.Equal("5", await db.ExecuteScalarAsync<string>("""
                SELECT prompt_version FROM knowledge.document_analysis_attempt WHERE contract_version = 'normalized-facts-v1'
                """));
            var question = await db.ExecuteScalarAsync<string>("""
                SELECT request_json::jsonb->>'input' FROM knowledge.document_analysis_attempt
                WHERE contract_version = 'verified-positions-v1' AND prompt_version = '4'
                """);
            using var blind = JsonDocument.Parse(question!);
            Assert.All(blind.RootElement.GetProperty("fonctions").EnumerateArray(), occurrence =>
                Assert.Equal(new[] { "n", "citations" }, occurrence.EnumerateObject().Select(field => field.Name)));
            var version = await db.ExecuteScalarAsync<string>("SELECT version FROM ingestion.document WHERE id = @ReadingDocumentId", new { fact.ReadingDocumentId });
            await new SnapshotStore(source).WithdrawAsync("bodacc", "observation", version!, token);
            Assert.Empty(await Read(notice));
            Assert.Equal(3, reply.Calls);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_normalized_facts"));

            Task<BodaccAdministrationFact[]> Read(BodaccNotice input) =>
                BodaccAdministration.ReadAsync(app.Services, input, company, token);
        });

    [PostgreSqlFact]
    public Task BiographyBodaccAdministrationCorroboratesRepresentationWithoutAttributingTheMandateToTheRepresentative() =>
        WithDatabase(async (source, db) =>
        {
            const string represented = "Atelier fictif";
            const string role = "Administrateur";
            const string representative = "EXEMPLE, Camille";
            const string representation = role + " " + represented + " représentée par " + representative;
            const string text = representation + ", Commissaire aux comptes : Autre société.";
            var office = JsonSerializer.SerializeToElement(new
            {
                numeroVoie = "1",
                typeVoie = "rue",
                nomVoie = "des Ateliers",
                codePostal = "75001",
                ville = "Paris"
            });
            var primary = new BodaccReference("B202400011234", new(2024, 1, 2), "123456782", represented, "Immatriculation", "registre");
            var supporting = new BodaccReference("B202400021234", new(2024, 4, 2), "123456790", "Société fictive", "Modification", "administration", "Société anonyme");
            BodaccNotice Notice(BodaccReference reference, string? administration) => new(reference.Id, reference.PublishedAt,
                "annonce", "modification", [reference.Siren], JsonSerializer.Serialize(new BodaccPeople(new("pm", reference.Name,
                    null, new(reference.Siren), reference.LegalForm, administration, office))), null);
            var original = Notice(primary, null);
            var notice = Notice(supporting, text);
            var company = BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)!.Company!;
            var url = new Uri("https://example.test/notice");
            var biography = new BiographyNotice("notice", "Camille", "Exemple", url, "Institution fictive", "Parcours", "Licence ouverte", "2025-01-01", null, []);
            var position = new BiographyPosition("position", "organization", represented, "company", "Direction", "private", "2023", "2024", "parcours");
            var entry = new BodaccCorroboration(biography.Id, url, biography.GivenName, biography.FamilyName, position.Id,
                position.OrganizationId, represented, position.Title, primary, supporting, RepresentationRole: role);
            var reply = new Reply();
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(source);
            builder.Services.AddSingleton(new DocumentExtraction(source, luna));
            const string grant = BodaccAdministration.Authorizations + ":0:";
            builder.Configuration["Canonical:DocumentAnalysis:Region"] = "Global";
            builder.Configuration["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            builder.Configuration[grant + "Reference"] = "qualification";
            builder.Configuration[grant + "MayUpload"] = "true";
            builder.Configuration[grant + "Id"] = notice.Id;
            builder.Configuration[grant + "Destination"] = luna.Destination;
            await using var app = builder.Build();
            using var records = new BodaccRepresentationReply(original, notice);
            using var client = new HttpClient(records, disposeHandler: false);
            var corrected = new List<string>();
            Task<BiographyOrganizationAttestation?> Observe() => BiographyBodaccEvidence.ObserveAsync(client, TimeProvider.System,
                entry, biography, position, default, (input, organization, token) => BodaccAdministration.ReadAsync(app.Services, input, organization, token),
                corrected.Add);

            Assert.Null(await Observe());
            Assert.Equal(0, reply.Calls);
            builder.Configuration[grant + "Sha256"] = BodaccAdministration.Fingerprint(notice);
            reply.Answers.Enqueue(JsonSerializer.Serialize(new RawFact("Représentation", [new(1, representation)])));
            reply.Answers.Enqueue(JsonSerializer.Serialize(new
            {
                n = 1,
                nature = "exercice",
                modalite = "affirme",
                titulaire = represented,
                fonction = role,
                representant = representative
            }) + "\n" + JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", representative, role), JsonSerializerOptions.Web));
            reply.Answers.Enqueue(string.Join('\n', new[] { 1, 2 }.Select(n => JsonSerializer.Serialize(new
            {
                n,
                titulaire = represented,
                fonction = role,
                representant = representative,
                nature = "exercice",
                organisme = (string?)null,
                debut = (CitedDate?)null,
                fin = (CitedDate?)null,
                affirmee = true,
                seule = true,
                preuves = new[] { new RawCitation(1, representation) }
            }, JsonSerializerOptions.Web))));
            var attestation = await BatchReplies.CompleteAsync(source, luna, BodaccAdministration.BatchSource(source, app.Configuration),
                () => Observe());
            Assert.Equal(3, reply.Calls);
            Assert.NotNull(attestation);
            Assert.True(attestation.IsEligible());
            Assert.Equal(primary.Siren, attestation.Siren);
            var evidence = Assert.Single(attestation.Sources, item => item.Support!.Kind == OrganizationSupportKind.EpisodeOrganization);
            Assert.NotNull(evidence.Support!.Reading);
            var fact = Assert.Single(await BodaccAdministration.ReadAsync(app.Services, notice, company, default));
            Assert.Equal(represented, fact.Holder);
            Assert.Equal(representative, fact.Representative);
            Assert.Equal(fact.ReadingAttemptId, evidence.Support.Reading.AttemptId);
            using var proof = JsonDocument.Parse(evidence.VerifiedFactsJson!);
            Assert.Equal("Représentation", proof.RootElement.GetProperty("transition").GetString());
            Assert.Equal(represented, proof.RootElement.GetProperty("representation").GetProperty("representedOrganization").GetString());
            Assert.Equal(representation, fact.Anchor);
            Assert.Equal(3, reply.Calls);

            var originalCompany = BodaccNotices.ReadEmbedded<BodaccPeople>(original.People)!.Company!;
            records.Primary = original with
            {
                People = JsonSerializer.Serialize(new BodaccPeople(originalCompany with
                {
                    RegisteredOffice = JsonSerializer.SerializeToElement(new
                    {
                        numeroVoie = "2",
                        typeVoie = "rue",
                        nomVoie = "des Ateliers",
                        codePostal = "75001",
                        ville = "Paris"
                    })
                }))
            };
            Assert.Null(await Observe());
            records.Primary = original;
            records.Corrected = true;
            Assert.Null(await Observe());
            Assert.Equal([supporting.Id], corrected);
            records.Corrected = false;
            var reading = proof.RootElement.GetProperty("reading");
            var review = reading.GetProperty("reviewAttemptId").GetGuid();
            var readingJson = reading.GetRawText();
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT ingestion.bodacc_reading_is_current(@Id, @readingJson::jsonb)", new { notice.Id, readingJson }));
            Assert.False(await db.ExecuteScalarAsync<bool>("""
                SELECT ingestion.bodacc_review_is_current(@Id, @readingJson::jsonb - 'reviewAttemptId' - 'reviewFactsSha256')
                """, new { notice.Id, readingJson }));
            Assert.Equal(1, await db.ExecuteAsync("UPDATE knowledge.document_analysis_binding SET withdrawn_at = transaction_timestamp() WHERE attempt_id = @review", new { review }));
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT ingestion.bodacc_reading_is_current(@Id, @readingJson::jsonb)", new { notice.Id, readingJson }));
            Assert.Null(await Observe());
            await new SnapshotStore(source).WithdrawAsync("bodacc", "document", notice.Id!, default);
            Assert.Null(await Observe());
            Assert.Equal(3, reply.Calls);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_normalized_facts"));
        });

    private sealed class BodaccRepresentationReply(BodaccNotice primary, BodaccNotice supporting) : HttpMessageHandler
    {
        public BodaccNotice Primary { get; set; } = primary;
        public bool Corrected { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var response = JsonSerializer.Serialize(new { total_count = 2, results = new[] { Primary, supporting } });
            if (query.Contains("typeavis in ('annulation','rectificatif')", StringComparison.Ordinal))
            {
                var corrected = new
                {
                    parutionavisprecedent = JsonSerializer.Serialize(new
                    {
                        nomPublication = "BODACC B",
                        numeroParution = supporting.Id![1..9],
                        numeroAnnonce = supporting.Id[9..]
                    })
                };
                var corrections = Corrected && query.Contains(supporting.Id[1..9], StringComparison.Ordinal) ? new[] { corrected } : [];
                response = JsonSerializer.Serialize(new { total_count = corrections.Length, results = corrections });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(response, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [PostgreSqlFact]
    public Task PaidFactsSurviveReplayButNeverTheWithdrawalOfTheirCapture() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var handler = new Reply();
            using var http = new HttpClient(handler);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var extractor = new DocumentExtraction(source, luna);
            var store = new SnapshotStore(source);
            var approval = await Capture(db, luna, "original");
            Assert.Equal("withdrawn", await extractor.RunAsync(approval with { InputSha256 = new string('b', 64) }, token));
            Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extractor.RunAsync(approval, token)));
            Assert.Equal("documented", await new DocumentExtraction(source, null).RunAsync(approval, token));
            var copy = await Capture(db, luna, "copy");
            Assert.Equal("documented", await extractor.RunAsync(copy, token));
            Assert.Equal(1, handler.Calls);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT jsonb_array_length(anchored_facts) FROM knowledge.document_analysis_attempt"));
            await store.WithdrawAsync("minutes", "observation", "original", token);
            Assert.Equal("withdrawn", await extractor.RunAsync(approval, token));

            Assert.Equal("documented", await extractor.RunAsync(copy, token));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE withdrawn_at IS NULL"));
            await store.WithdrawAsync("minutes", "document", "copy", token);
            // The former charge is no longer reusable, but its erasure is not a ban on a different document.
            var independent = await Capture(db, luna, "independent");
            Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extractor.RunAsync(independent, token)));
            var next = await Capture(db, luna, "corrected");
            handler.BeforeReply = () => store.WithdrawAsync("minutes", "document", "corrected", token);
            Assert.Equal("withdrawn", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => extractor.RunAsync(next, token)));
            Assert.Equal(3, handler.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE request_json IS NULL AND response_json IS NULL AND anchored_facts IS NULL AND settled_cost_usd > 0
                """));
        });

    [PostgreSqlFact]
    public Task NormalizationIsBoundToOneExtractionAndReplaysWithoutPayment() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var job = await Capture(db, luna, "first");
            Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => reader.RunAsync(job, token)));
            var id = await db.ExecuteScalarAsync<Guid>("SELECT id FROM knowledge.document_raw_facts");

            var other = await Capture(db, luna, "another");
            Assert.Equal("missing-extraction", await reader.RunAsync(other, token, id));
            var offline = new DocumentExtraction(source, null);
            Assert.Equal("transfer-pending", await offline.RunAsync(job, token, id));
            // A pending normalization from V4 must remain due on its original schedule.
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET documentary_generation = 4,
                    next_attempt_at = statement_timestamp() + interval '1 day'
                WHERE outcome = 'transfer-pending'
                """);
            Assert.Equal("transfer-pending", await reader.RunAsync(job, token, id));
            Assert.Equal(1, reply.Calls);
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE outcome = 'transfer-pending'
                """);
            reply.Text = """{"n":1,"nature":"nomination","fonction":"présidente","titulaire":"Inconnue","date":{"texte":"2024","valeur":null}}""";
            Assert.Equal("normalized", await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => reader.RunAsync(job, token, id)));
            Assert.Equal("présidente", await db.ExecuteScalarAsync<string>("""
                SELECT anchored_facts -> 0 ->> 'fonction' FROM knowledge.document_analysis_attempt
                WHERE raw_attempt_id = @id AND anchored_facts -> 0 ->> 'titulaire' IS NULL
                """, new { id }));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET documentary_generation = 0 WHERE outcome = 'normalized'
                """);
            Assert.Equal("normalized", await offline.RunAsync(job, token, id));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_binding AS b JOIN knowledge.document_normalized_facts AS n
                  ON b.attempt_id = n.attempt_id
                WHERE n.raw_attempt_id = @id AND n.facts -> 0 ->> 'fonction' = 'présidente'
                  AND b.reconciliation @> '[{"target":"concept","outcome":"waiting"}]'
                """, new { id }));
            Assert.Equal("documented", await reader.RunAsync(other, token));
            Assert.Equal("normalized", await reader.RunAsync(other, token, id));
            Assert.Equal(2, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE reconciliation IS NOT NULL"));
            await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_attempt SET anchored_facts = '[]', conversion_generation = conversion_generation + 1
                WHERE raw_attempt_id IS NOT NULL
                """);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE reconciliation IS NOT NULL"));
            Assert.Equal(0, await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_attempt SET anchored_facts = '[{"n":1}]' WHERE raw_attempt_id IS NOT NULL
                """));
            var store = new SnapshotStore(source);
            await store.WithdrawAsync("minutes", "document", "first", token);
            await store.WithdrawAsync("minutes", "document", "another", token);
            Assert.Equal(4, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt AS a
                JOIN knowledge.document_analysis_binding AS b ON b.attempt_id = a.id
                WHERE a.request_json IS NULL AND a.response_json IS NULL AND a.anchored_facts IS NULL AND b.reconciliation IS NULL
                """));
        });

    [PostgreSqlFact]
    public Task ExplicitThrottlingReleasesTheReservationAndDefersTheJob() =>
        WithDatabase(async (source, db) =>
        {
            using var http = new HttpClient(new Reply { Limited = true });
            var luna = new LunaResponses(http, "test", "qualification", false);
            var job = await Capture(db, luna, "first");
            var result = await BatchReplies.CompleteAsync(source, luna, Minutes,
                () => new DocumentExtraction(source, luna).RunAsync(job, CancellationToken.None));
            Assert.Equal("rate-limited", result);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT budget.reserved_usd = 0 AND attempt.settled_cost_usd = 0 AND attempt.status = 'retryable_failure'
                   AND job.next_attempt_at > now() + interval '4 minutes' AND job.lease_token IS NULL
                FROM knowledge.document_analysis_daily_budget AS budget
                JOIN knowledge.document_analysis_attempt AS attempt USING (budget_day)
                JOIN knowledge.enrichment_request AS job ON job.request_key = attempt.origin_request_key
                """));
        });

    [PostgreSqlFact]
    public Task APartialReadingAddsEvidenceWithoutReplacingAnotherValidFact() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var admission = new DocumentAdmission(source);
            var store = new SnapshotStore(source);
            var projection = new IdentityProjection(source);

            async Task<(DocumentApproval Document, DocumentPublication Publication)> Prepare(string key, string[] roles)
            {
                var lines = roles.Select(role => $"Alix Fictivel est {role} du Conseil fictif.").ToArray();
                var doc = await Capture(db, luna, key, lines);
                reply.Text = string.Join('\n', lines.Select((line, i) =>
                    JsonSerializer.Serialize(new { fait = line, preuves = new[] { new { passage = i + 1, citation = line } } })));
                Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                    () => reader.RunAsync(doc, token)));
                var raw = await db.ExecuteScalarAsync<Guid>(
                    "SELECT id FROM knowledge.document_raw_facts WHERE input_document_id = @DocumentId", doc);
                reply.Text = string.Join('\n', roles.Select((role, i) => JsonSerializer.Serialize(new
                {
                    n = i + 1,
                    nature = "exercice",
                    modalite = "affirme",
                    titulaire = "Alix Fictivel",
                    fonction = role,
                    organisme = "Conseil fictif"
                })));
                Assert.Equal("normalized", await BatchReplies.CompleteAsync(source, luna, Minutes,
                    () => reader.RunAsync(doc, token, raw)));
                var (id, hash) = await db.QuerySingleAsync<(Guid, string)>("""
                    SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex')
                    FROM knowledge.document_normalized_facts WHERE document_id = @DocumentId
                    """, doc);
                return (doc, new DocumentPublication(id, hash, "notice-1", "Alix", "Fictivel", "assertion",
                    roles.Select((role, i) => new PositionVerification(i + 1, [i + 1], "exercice", role, "Conseil fictif",
                        Aliases: [$"{key}:{i}"])).ToArray(), true));
            }

            Task Project(SnapshotResult batch) => projection.ProjectAsync(
                ObservationBatchAccepted.Create(batch.BatchId!.Value, "minutes", batch.Revision), token);
            async Task<string[]> Titles() => (await db.QueryAsync<string>(
                "SELECT title FROM read_model.position ORDER BY title")).ToArray();

            var (original, first) = await Prepare("first", ["directrice", "membre"]);
            Assert.Null(await admission.AcceptAsync(original, first with { MayPublish = false }, token));
            Assert.Null(await admission.AcceptAsync(original, first with { FactsSha256 = new string('b', 64) }, token));
            var invalid = first.Facts[0] with { Title = "présidente" };
            await Project((await admission.AcceptAsync(original, first with { Facts = [invalid, .. first.Facts] }, token))!);
            var (next, partial) = await Prepare("second", ["directrice"]);
            await Project((await admission.AcceptAsync(next, partial, token))!);
            Assert.Equal("unchanged", (await admission.AcceptAsync(next, partial, token))!.Outcome);
            Assert.Equal(["directrice", "membre"], await Titles());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.secondary_document_position"));
            var person = await db.QuerySingleAsync<Guid>("SELECT person_id FROM read_model.position WHERE title = 'directrice'");
            await using var app = await StartApiAsync(source);
            using var api = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var chronology = $"/api/canonical/entities/{person}/chronology";
            var page = await api.GetFromJsonAsync<JsonElement>(chronology, token);
            var director = Assert.Single(page.GetProperty("items").EnumerateArray(), role => role.GetProperty("title").GetString() == "directrice");
            var proof = Assert.Single(director.GetProperty("factEvidence").EnumerateArray());
            var link = "/api/canonical/sources/" + proof.GetProperty("sourceReference").GetString();
            Assert.Equal(HttpStatusCode.OK, (await api.GetAsync(link, token)).StatusCode);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.supported_position p
                JOIN ingestion.observation_document d USING (observation_id) WHERE d.document_id = @DocumentId
                """, original));

            var replaced = await db.ExecuteScalarAsync<string>(
                "SELECT external_id FROM knowledge.document_support WHERE 'first:0' = ANY(aliases)");
            var correction = partial with { Facts = [partial.Facts[0] with { Replaces = replaced }] };
            await Project((await admission.AcceptAsync(next, correction, token))!);
            Assert.Equal("unchanged", (await admission.AcceptAsync(next, correction, token))!.Outcome);
            Assert.Equal(["directrice", "membre"], await Titles());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.secondary_document_position"));
            await store.WithdrawAsync("minutes", "document", "second", token);
            Assert.Null(await admission.AcceptAsync(next, partial, token));
            await projection.RebuildAsync("minutes", token);
            Assert.Equal(["membre"], await Titles());
            Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(link, token)).StatusCode);

            await store.WithdrawAsync("minutes", "observation", "former-key", token);
            var revised = first.Facts[1] with { Aliases = ["former-key"] };
            Assert.Null(await admission.AcceptAsync(original, first with { Facts = [revised] }, token));
            Assert.Null(await admission.AcceptAsync(original, first, token));
            Assert.Empty(await Titles());
            Assert.Equal(4, reply.Calls);
        });

    [PostgreSqlFact]
    public Task ADeclaredRoleUsesTheVerifiedRowAuthorWithoutInventingAnEmployerOrADay() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var admission = new DocumentAdmission(source);
            var projection = new IdentityProjection(source);
            var store = new SnapshotStore(source);
            const string line = "Présidente depuis mars 2024";
            async Task<(DocumentApproval, DocumentPublication)> Read(string row, string text, string normalized, PositionVerification fact)
            {
                var field = await Capture(db, luna, row + "/role", [text], ["observation:" + row, "observation:person"]);
                reply.Text = JsonSerializer.Serialize(new { fait = text, preuves = new[] { new { passage = 1, citation = text } } });
                Assert.Equal("documented", await BatchReplies.CompleteAsync(source, luna, Minutes,
                    () => reader.RunAsync(field, token)));
                var raw = await db.ExecuteScalarAsync<Guid>(
                    "SELECT id FROM knowledge.document_raw_facts WHERE input_document_id = @DocumentId", field);
                reply.Text = normalized;
                Assert.Equal("normalized", await BatchReplies.CompleteAsync(source, luna, Minutes,
                    () => reader.RunAsync(field, token, raw)));
                var (id, hash) = await db.QuerySingleAsync<(Guid, string)>("""
                    SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex')
                    FROM knowledge.document_normalized_facts WHERE document_id = @DocumentId
                    """, field);
                return (field, new(id, hash, "person", "Alix", "Fictivel", "declaration", [fact], true));
            }

            var check = new PositionVerification(1, [1], "exercice", "Présidente", null, "2024-03");
            var (doc, approval) = await Read("row", line, """
                {"n":1,"nature":"exercice","modalite":"affirme","fonction":"Présidente","debut":{"texte":"mars 2024","valeur":"2024-03"}}
                """, check);
            var document = new ObservationDocument("export", "1", "council", "session", "https://example.org/",
                "test", DateTimeOffset.UtcNow, new DateOnly(2024, 5, 1), doc.Sha256);
            var snapshot = new ObservationSnapshot("minutes", document, [
                new PersonObservation(new("person", "header", "declaration", null, []), "person", "Alix", "Fictivel"),
                new PositionObservation(new("row", "row", "declaration", null, []), "person", null, line,
                    "elected_mandate", "unknown"),
                new PositionObservation(new("row2", "row2", "declaration", null, []), "person", null, "Membre",
                    "elected_mandate", "unknown")
            ], 3, 0, new Dictionary<string, int>());
            var original = await store.AcceptAsync(snapshot, token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(original.BatchId!.Value, "minutes", original.Revision), token);

            Assert.Null(await admission.AcceptAsync(doc, approval with { GivenName = "Autre" }, token));
            Assert.Null(await admission.AcceptAsync(doc, approval with { Facts = [check with { StartsOn = "2024-03-01" }] }, token));
            var result = Assert.IsType<SnapshotResult>(await admission.AcceptAsync(doc, approval, token));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.identity"));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT p.assertion_kind = 'declaration' AND p.organization_id IS NULL AND detail.effective_from_precision = 'month'
                FROM read_model.position p JOIN ingestion.position_observation detail USING (observation_id)
                WHERE p.title = 'Présidente'
                """));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            var earlier = document with { PublishedOn = new DateOnly(2024, 4, 1), Version = "0" };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(snapshot with { Document = earlier }, token));

            var (next, second) = await Read("row2", "Membre",
                """{"n":1,"nature":"exercice","modalite":"affirme","fonction":"Membre"}""",
                new(1, [1], "exercice", "Membre", null));
            result = Assert.IsType<SnapshotResult>(await admission.AcceptAsync(next, second, token));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Task<IEnumerable<string>> Titles() => db.QueryAsync<string>("SELECT title FROM read_model.position ORDER BY observation_id");
            Assert.Equal([line, "Membre", "Présidente"], await Titles());
            var key = await db.ExecuteScalarAsync<string>("SELECT external_id FROM knowledge.document_support WHERE document_id = @DocumentId", next);
            await store.WithdrawAsync("minutes", "observation", key!, token);
            Assert.Equal([line, "Présidente"], await Titles());
            await store.WithdrawAsync("minutes", "observation", "row2", token);
            Assert.Equal([line, "Présidente"], await Titles());

            var corrected = snapshot with
            {
                Document = document with { Version = "2", PublishedOn = new DateOnly(2024, 6, 1), Sha256 = new string('b', 64) },
                Observations = [new PersonObservation(new("person", "header", "declaration", null, []), "person", "Autre", "Fictivel")],
                Received = 1
            };
            result = await store.AcceptAsync(corrected, token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Assert.Empty(await Titles());
            await projection.RebuildAsync("minutes", token);
            Assert.Empty(await Titles());
            Assert.Null(await admission.AcceptAsync(doc, approval, token));
        });

    [PostgreSqlFact]
    public Task WithdrawingOneReviewedHatvpTwinPreservesTheOther() => CheckHatvpTwinWithdrawal("2022", "2024");

    [PostgreSqlFact]
    public Task WithdrawingOneReviewedHatvpTwinPreservesTheOtherWithoutDates() => CheckHatvpTwinWithdrawal(null, null);

    [PostgreSqlFact]
    public Task ReviewedEmploymentKeepsItsOwnProofUntilTheLastWithdrawal() =>
        CheckHatvpTwinWithdrawal("2025", "2025", parliamentary: true);

    private static Task CheckHatvpTwinWithdrawal(string? start, string? end, bool parliamentary = false) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = HatvpConnector.Source;
            var title = parliamentary ? "Collaboratrice parlementaire" : "Direction technique";
            var employer = parliamentary ? "Alix Sureau-Exemple" : "Atelier fictif";
            var section = parliamentary ? "activProfCinqDerniereDto" : "participationDirigeantDto";
            var token = CancellationToken.None;
            var dates = start is null ? "" : $"<dateDebut>{start}</dateDebut><dateFin>{end}</dateFin>";
            var row = parliamentary
                ? $"<items><employeur>{employer}</employeur><description>{title}</description>{dates}</items>"
                : $"<items><nomSociete>{employer}</nomSociete><activite>{title}</activite>{dates}</items>";
            var reply = new Reply { Xml = DeclarationXml(section, row + row) };
            using var provider = new HttpClient(reply, disposeHandler: false);
            await using var app = DeclarationReader(dataSource, provider, reply, title, section, TimeProvider.System);
            CanonicalReads.MapCanonicalReads(app);
            app.Urls.Add("http://127.0.0.1:0");

            var projection = new IdentityProjection(dataSource);
            var stored = await HatvpDeclarationFields.ImportAsync(app.Services, token);
            var original = ObservationBatchAccepted.Create(stored.BatchId!.Value, source, stored.Revision);
            await projection.ProjectAsync(original, token);
            var (person, nativeKey) = await db.QuerySingleAsync<(Guid, string)>(
                "SELECT person_id, external_id FROM read_model.position");
            Assert.Equal("accepted", await BatchReplies.CompleteAsync(dataSource, app.Services.GetRequiredService<LunaResponses>(),
                HatvpDeclarationFields.BatchSource(app.Configuration), () => HatvpDeclarationFields.EnrichAsync(app.Services, token)));
            Assert.Equal(3, reply.Calls);
            var (id, version) = await db.QuerySingleAsync<(Guid, long)>(
                "SELECT id, revision FROM ingestion.batch ORDER BY revision DESC LIMIT 1");
            var latest = ObservationBatchAccepted.Create(id, source, version);
            await projection.ProjectAsync(latest, token);
            var supports = (await db.QueryAsync<(string Key, string Locator, string FactKey, long Origin)>("""
                SELECT s.external_id, s.approved ->> 'Locator', s.fact_key, s.original_observation_id
                FROM knowledge.document_support s
                JOIN knowledge.document_analysis_binding review ON review.input_document_id = s.reviewed_field_id
                  AND review.attempt_id = (s.approved ->> 'Review')::uuid AND review.withdrawn_at IS NULL
                ORDER BY s.approved ->> 'Locator'
                """)).ToArray();
            Assert.Equal(2, supports.Length);
            Assert.NotEqual(supports[0].Locator, supports[1].Locator);
            Assert.Equal(supports[0].FactKey, supports[1].FactKey);
            Assert.Equal(supports[0].Origin, supports[1].Origin);
            if (parliamentary)
            {
                var assembly = DeclaredParliamentaryEmploymentTests.Assembly() with { MinimumCoverage = new Dictionary<string, int>() };
                var accepted = await new SnapshotStore(dataSource).AcceptAsync(assembly, token);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, assembly.Source, accepted.Revision), token);
            }
            var retired = supports[0];
            var survivor = supports[1];

            await app.StartAsync(token);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            string ProofUrl(string key, long revision) => "/api/canonical/sources/" + CanonicalReads.Reference("position", source, revision, key);
            var nativeUrl = ProofUrl(nativeKey, original.Revision);
            var retiredUrl = ProofUrl(retired.Key, latest.Revision);
            var survivorUrl = ProofUrl(survivor.Key, latest.Revision);

            async Task AssertPositionAndEdgeAsync(string expectedKey)
            {
                var positions = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/positions", token);
                var position = Assert.Single(positions.GetProperty("items").EnumerateArray());
                Assert.Equal(expectedKey, position.GetProperty("observationKey").GetString());
                Assert.Equal(title, position.GetProperty("title").GetString());
                Assert.Equal(employer, position.GetProperty("organizationName").GetString());
                Assert.Equal("2025-02-01", position.GetProperty("filedOn").GetString());
                Assert.NotNull(position.GetProperty("declarationReference").GetString());
                Assert.Equal(start, position.GetProperty("effectiveFrom").GetString());
                Assert.Equal(end, position.GetProperty("effectiveTo").GetString());
                var neighbors = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/{person}/neighbors", token);
                var edge = Assert.Single(neighbors.GetProperty("items").EnumerateArray(),
                    item => (item.GetProperty("relationshipType").GetString() == "DECLARED_EMPLOYED_BY") == parliamentary);
                Assert.Equal(employer, edge.GetProperty("to").GetProperty("name").GetString());
                var proof = await http.GetFromJsonAsync<JsonElement>(
                    $"/api/canonical/graph/edges/{edge.GetProperty("edgeId").GetInt64()}/evidence?rootId={person}", token);
                Assert.Equal(expectedKey, proof.GetProperty("proof").GetProperty("observationKey").GetString());
                if (parliamentary)
                {
                    var readings = position.TryGetProperty("factEvidence", out var peers)
                        ? peers.EnumerateArray().Select(piece => piece.GetProperty("observationKey").GetString()).Order().ToArray()
                        : [];
                    Assert.Equal(expectedKey == nativeKey ? new[] { retired.Key, survivor.Key }.Order().ToArray() : [], readings);
                    var jobs = await http.GetFromJsonAsync<JsonElement>("/api/canonical/declared-collaborations?q=Sureau", token);
                    var job = Assert.Single(jobs.GetProperty("items").EnumerateArray());
                    var activity = job.GetProperty("evidence")[0];
                    Assert.Equal(expectedKey, activity.GetProperty("observationKey").GetString());
                    Assert.Equal(HatvpConnector.ExportUrl, activity.GetProperty("documentUrl").GetString());
                    var url = "/api/canonical/sources/" + activity.GetProperty("sourceReference").GetString();
                    var xml = await http.GetFromJsonAsync<JsonElement>(url, token);
                    Assert.Equal("2025-02-01", xml.GetProperty("filedAt").GetString());
                    Assert.Equal(expectedKey == nativeKey ? retired.Locator : survivor.Locator, xml.GetProperty("locator").GetString());
                    return;
                }
                var others = proof.GetProperty("corroboratingProofs").EnumerateArray()
                    .Select(x => x.GetProperty("proof").GetProperty("observationKey").GetString()).Order();
                Assert.Equal(expectedKey == nativeKey ? new[] { retired.Key, survivor.Key }.Order().ToArray() : [], others.ToArray());
            }

            async Task AssertSurvivorAsync()
            {
                await AssertPositionAndEdgeAsync(survivor.Key);
                var proof = await http.GetFromJsonAsync<JsonElement>(survivorUrl, token);
                Assert.Equal(survivor.Key, proof.GetProperty("observationKey").GetString());
                Assert.Equal(survivor.Locator, proof.GetProperty("locator").GetString());
                Assert.Null(proof.GetProperty("originalSourceReference").GetString());
                Assert.Equal("2025-02-01", proof.GetProperty("filedAt").GetString());
                using var deposit = await http.GetAsync("/api/canonical/sources/" + proof.GetProperty("declarationReference").GetString(), token);
                Assert.Equal(HttpStatusCode.OK, deposit.StatusCode);
                using var withdrawn = await http.GetAsync(retiredUrl, token);
                Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);
                using var collective = await http.GetAsync(nativeUrl, token);
                Assert.Equal(HttpStatusCode.NotFound, collective.StatusCode);
            }

            await AssertPositionAndEdgeAsync(nativeKey);
            await new SnapshotStore(dataSource).WithdrawAsync(source, "observation", retired.Key, token);
            Assert.Equal(retired.Key, await db.QuerySingleAsync<string>("SELECT external_id FROM ingestion.withdrawal"));
            await AssertSurvivorAsync();

            await projection.ProjectAsync(original, token);
            await projection.ProjectAsync(latest, token);
            Assert.True(await projection.RebuildAsync(source, token));
            await AssertSurvivorAsync();

            if (parliamentary)
            {
                // The next export changes only a neighbouring filing. The XML proof remains the original one.
                reply.Xml = DeclarationXml(section, row + row, 1002);
                reply.Modified = DateTimeOffset.UtcNow;
                var refreshed = await HatvpDeclarationFields.ImportAsync(app.Services, token);
                Assert.Equal("accepted", refreshed.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(refreshed.BatchId!.Value, source, refreshed.Revision), token);
                await AssertSurvivorAsync();

                await new SnapshotStore(dataSource).WithdrawAsync(source, "observation", survivor.Key, token);
                Assert.Empty(await db.QueryAsync<long>("SELECT observation_id FROM read_model.declared_parliamentary_employment"));
                Assert.Empty(await db.QueryAsync<long>("SELECT edge_id FROM read_model.declared_employment_graph_edge"));
            }
        });

    private sealed class CollectionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [PostgreSqlFact]
    public Task LocalPollsAndRestartsKeepTheLastSuccessfulXmlCheck() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string title = "Direction technique";
            const string section = "participationDirigeantDto";
            const string row = "<items><nomSociete>Atelier fictif</nomSociete><activite>" + title + "</activite></items>";
            var reply = new Reply { Xml = DeclarationXml(section, row) };
            var clock = new CollectionClock();
            using var provider = new HttpClient(reply, disposeHandler: false);
            await using var app = DeclarationReader(dataSource, provider, reply, title, section, clock);
            var schedule = new CanonicalWorker.CollectionSchedule(HatvpConnector.Source, HatvpObservations.MappingVersion, TimeSpan.FromDays(1));
            async Task<TimeSpan> PollAsync()
            {
                // Restart the worker between polls. Only PostgreSQL carries the acquisition deadline.
                using var worker = new CanonicalWorker.SnapshotCollection([schedule], app.Services, dataSource, clock,
                    app.Services.GetRequiredService<ILogger<CanonicalWorker.SnapshotCollection>>());
                return await worker.RunOnceAsync(schedule, default);
            }

            Assert.Equal(TimeSpan.FromSeconds(15), await PollAsync());
            var (batch, accepted) = await db.QuerySingleAsync<(Guid, DateTime)>("SELECT id, accepted_at FROM ingestion.batch");
            var first = new DateTimeOffset(accepted, TimeSpan.Zero);
            clock.Now = first.AddDays(1);
            Assert.Equal(TimeSpan.FromSeconds(15), await PollAsync());
            clock.Now = clock.Now.AddSeconds(15);
            Assert.Equal(TimeSpan.FromSeconds(15), await PollAsync());
            Assert.Equal(2, reply.Downloads);

            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(batch, schedule.Source, 1), default);
            await db.ExecuteAsync("""
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day, reserved_usd)
                VALUES ((now() AT TIME ZONE 'Europe/Paris')::date, @limit)
                """, new { limit = OpenAiBudget.DailyLimitUsd });
            Assert.Equal(TimeSpan.FromMinutes(15), await PollAsync());
            Assert.Equal(0, reply.Calls);
            await db.ExecuteAsync("UPDATE knowledge.document_analysis_daily_budget SET reserved_usd = 0");
            clock.Now = clock.Now.AddMinutes(15);
            Assert.Equal(TimeSpan.FromMinutes(15), await BatchReplies.CompleteAsync(dataSource, app.Services.GetRequiredService<LunaResponses>(),
                HatvpDeclarationFields.BatchSource(app.Configuration), PollAsync));
            Assert.Equal(3, reply.Calls);
            Assert.Equal(2, reply.Downloads);

            clock.Now = first.AddDays(2);
            await PollAsync();
            clock.Now = clock.Now.AddMinutes(15);
            await PollAsync();
            Assert.Equal(3, reply.Downloads);
            Assert.Equal(3, reply.Calls);
            Assert.Equal(accepted, await db.QuerySingleAsync<DateTime>("SELECT accepted_at FROM ingestion.batch WHERE publication_scope = ''"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));

            clock.Now = first.AddDays(3);
            reply.Xml = "<declarations/>";
            await Assert.ThrowsAsync<InvalidDataException>(PollAsync);
            clock.Now = clock.Now.AddMinutes(15);
            reply.Xml = DeclarationXml(section, row, 1002);
            reply.Modified = clock.Now;
            Assert.Equal(TimeSpan.FromSeconds(15), await PollAsync());
            clock.Now = clock.Now.AddSeconds(15);
            await PollAsync();
            Assert.Equal(5, reply.Downloads);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch WHERE publication_scope = ''"));
        });

    private static string DeclarationXml(string section, string rows, int secondId = 2)
    {
        string Filing(int id) => $"""
            <declaration><uuid>00000000-0000-4000-8000-{(id == 2 ? secondId : id):D12}</uuid><declarationVersion>1</declarationVersion>
              <dateDepot>01/02/2025</dateDepot>
              <general><typeDeclaration><id>DIA</id></typeDeclaration>
                <declarant><prenom>Alix</prenom><nom>Fictivel</nom></declarant></general>
              {(id == 1 ? $"<{section}><items>{rows}</items></{section}>" : "")}
            </declaration>
            """;
        return $"<declarations>{string.Concat(Enumerable.Range(1, 1001).Select(Filing))}</declarations>";
    }

    private static WebApplication DeclarationReader(Npgsql.NpgsqlDataSource dataSource, HttpClient provider, Reply reply,
        string title, string section, TimeProvider clock)
    {
        var raw = new RawFact(title, [new(1, title)]);
        reply.Answers.Enqueue(JsonSerializer.Serialize(raw));
        reply.Answers.Enqueue(JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", Fonction: title), JsonSerializerOptions.Web));
        reply.Answers.Enqueue(JsonSerializer.Serialize(new PositionReview(title, null, null, null, true, true, raw.Citations),
            JsonSerializerOptions.Web));
        var luna = new LunaResponses(provider, "test", "qualification", false);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.Services.AddSingleton(dataSource);
        builder.Services.AddSingleton<JournalRecovery>();
        builder.Services.AddSingleton<CanonicalReads>();
        builder.Services.AddHttpClient(HatvpConnector.Source).ConfigurePrimaryHttpMessageHandler(() => reply);
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton<HatvpConnector>();
        builder.Services.AddSingleton(luna);
        builder.Services.AddSingleton(new DocumentExtraction(dataSource, luna));
        const string grant = HatvpDeclarationFields.Authorizations + ":0:";
        builder.Configuration[grant + "AllEditions"] = "true";
        builder.Configuration[grant + "Reference"] = "qualification";
        builder.Configuration[grant + "Destination"] = luna.Destination;
        builder.Configuration[grant + "MayPublish"] = "true";
        builder.Configuration[grant + "MayUpload"] = "true";
        builder.Configuration[grant + "Sections:0:Section"] = section;
        builder.Configuration[grant + "Sections:0:IncludeOrganization"] = "true";
        return builder.Build();
    }

    [PostgreSqlFact]
    public Task QualificationBindsTheExactInputAndReusesAnAnswerAfterUploadPermissionEnds() =>
        WithDatabase(async (database, db) =>
        {
            var reply = new Reply();
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var approval = await Capture(db, luna, "session");
            const string grant = DocumentQualification.Grants + ":0:";
            var settings = new ConfigurationManager
            {
                ["Canonical:DocumentAnalysis:Region"] = "Global",
                ["Canonical:DocumentAnalysis:ProjectId"] = "qualification",
                [grant + "Database"] = db.Database,
                [grant + "Source"] = "minutes",
                [grant + "Id"] = approval.DocumentId.ToString(),
                [grant + "Sha256"] = approval.Sha256,
                [grant + "InputSha256"] = approval.InputSha256,
                [grant + "Reference"] = "qualification",
                [grant + "Destination"] = luna.Destination
            };
            var registrations = new ServiceCollection();
            registrations.AddSingleton(database);
            registrations.AddSingleton<IConfiguration>(settings);
            registrations.AddSingleton(TimeProvider.System);
            registrations.AddSingleton(new DocumentExtraction(database, luna));
            registrations.AddHttpClient();
            SourceCatalog.RegisterDocumentBatches(registrations, settings);
            await using var services = registrations.BuildServiceProvider();
            var policy = services.GetServices<DocumentBatchSource>().Single(p => p.Source == "minutes");
            Task<string> Read() => DocumentQualification.ReadAsync(services, approval, null, default);
            Assert.Equal("transfer-pending", await Read());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            settings[grant + "MayUpload"] = "true";
            Assert.Equal("BatchPending", await Read());
            settings[grant + "InputSha256"] = new string('b', 64);
            Assert.True(await BatchReplies.DrainAsync(database, luna, policy));
            Assert.Equal(0, reply.Calls);
            settings[grant + "InputSha256"] = approval.InputSha256;
            Assert.Equal("documented", await BatchReplies.CompleteAsync(database, luna, policy, Read));
            settings[grant + "MayUpload"] = "false";
            Assert.Equal("documented", await Read());
            Assert.Equal(1, reply.Calls);
        });

    [PostgreSqlFact]
    public Task AValidationErrorIsolatesOnlyTheIdentifiedLine() => CheckFileRefusalAsync(validation: true);

    [PostgreSqlFact]
    public Task ARejectedBatchCreationIsRetriedAsSeparateRequests() => CheckFileRefusalAsync(validation: false);

    private static Task CheckFileRefusalAsync(bool validation) =>
        WithDatabase(async (database, db) =>
        {
            var reply = new Reply { RejectCreation = !validation, InvalidLine = validation ? 2 : null };
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var extraction = new DocumentExtraction(database, luna);
            var first = await Capture(db, luna, "first");
            var second = await Capture(db, luna, "second", [.. Passages, "Rectificatif."]);
            Assert.Equal("BatchPending", await extraction.RunAsync(first, default));
            Assert.Equal("BatchPending", await extraction.RunAsync(second, default));
            await BatchReplies.DrainAsync(database, luna, Minutes);
            Assert.Equal(0, reply.Calls);
            Assert.Equal(0, reply.RemainingFiles);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE status = 'retryable_failure' AND settled_cost_usd = 0
                """));
            Assert.Equal(validation ? 1 : 2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.enrichment_request
                WHERE outcome = 'openai-batch-rejected' AND next_attempt_at > statement_timestamp()
                """));
            reply.RejectCreation = false;
            reply.InvalidLine = null;
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()");
            Assert.Equal("BatchPending", await extraction.RunAsync(first, default));
            Assert.Equal("BatchPending", await extraction.RunAsync(second, default));
            await BatchReplies.DrainAsync(database, luna, Minutes);
            Assert.Equal("documented", await extraction.RunAsync(first, default));
            Assert.Equal("documented", await extraction.RunAsync(second, default));
            Assert.Equal(2, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(DISTINCT remote_batch_id) FROM knowledge.document_analysis_attempt
                WHERE status = 'response_received'
                """));
            Assert.Equal(0, reply.RemainingFiles);
        });

    [PostgreSqlFact]
    public Task LosingTheWorkerWhileWaitingForWithdrawalLocksLeavesTheFileReady() =>
        WithDatabase(async (database, db) =>
        {
            var reply = new Reply();
            using var provider = new HttpClient(reply);
            var luna = new LunaResponses(provider, "test", "qualification", false);
            var extraction = new DocumentExtraction(database, luna);
            var approval = await Capture(db, luna, "first");
            var batches = new DocumentBatches(database, luna, new[] { Minutes }.ToDictionary(p => p.Source), null);
            Assert.Equal("BatchPending", await extraction.RunAsync(approval, default));
            await batches.ProcessAsync(default);
            await using (var tx = await db.BeginTransactionAsync())
            {
                await SnapshotStore.LockSourceAsync(db, tx, "minutes", default);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var observer = await database.OpenConnectionAsync(stop.Token);
                var blocked = batches.ProcessAsync(stop.Token);
                while (!blocked.IsCompleted && !await observer.ExecuteScalarAsync<bool>("""
                    SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database()
                        AND @blocker = ANY(pg_blocking_pids(pid)))
                    """, new { blocker = db.ProcessID }))
                    await Task.Delay(20, stop.Token);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
                Assert.Equal("uploaded", await db.ExecuteScalarAsync<string>(
                    "SELECT phase FROM knowledge.document_analysis_remote_batch", transaction: tx));
            }
            Assert.Equal(0, reply.Calls);
            await BatchReplies.DrainAsync(database, luna, Minutes);
            Assert.Equal("documented", await extraction.RunAsync(approval, default));
            Assert.Equal(1, reply.Calls);
            Assert.Equal(0, reply.RemainingFiles);
        });

    private static async Task<DocumentApproval> Capture(Npgsql.NpgsqlConnection db, LunaResponses luna, string key,
        string[]? passages = null, string[]? aliases = null)
    {
        var input = JsonSerializer.Serialize(new
        {
            Contract = "document-v1",
            Authorization = "qualification",
            luna.Destination,
            Passages = passages ?? (key == "corrected" ? [.. Passages, "Rectificatif."] : Passages),
            Groups = Array.Empty<string>(),
            Aliases = aliases ?? ["observation:" + key]
        });
        await db.ExecuteAsync("""
            INSERT INTO ingestion.source (key) VALUES ('minutes') ON CONFLICT DO NOTHING;
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                sha256, analysis_input)
            VALUES ('minutes', @key, '1', 'council', 'session', 'https://example.org/', 'test', now(),
                repeat('a',64), @input::jsonb)
            """, new { key, input });
        return await db.QuerySingleAsync<DocumentApproval>("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
            FROM ingestion.available_document_reading WHERE source = 'minutes' AND @key = ANY(document_keys)
            """, new { key });
    }

    private static string Response(string text, string status = "completed") => JsonSerializer.Serialize(new
    {
        model = LunaResponses.Model,
        status,
        output = new[] { new { type = "message", role = "assistant", status, content = new[] { new { type = "output_text", text } } } },
        usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
    });

    private static readonly DocumentBatchSource Minutes = new("minutes", () => true,
        (_, ids, _) => Task.FromResult(ids.ToHashSet()), (_, _) => Task.FromResult<SnapshotResult?>(null));

    private sealed class Reply : BatchReplies
    {
        public string Text { get; set; } = """{"fait":"élection","preuves":[{"passage":1,"citation":"élit sa présidente"}]}""";
        public string? Xml { get; set; }
        public DateTimeOffset? Modified { get; set; }
        public Queue<string> Answers { get; } = new();
        public int? RejectAt { get; set; }
        public bool Limited { get; init; }
        public int Downloads { get; private set; }
        public Func<Task>? BeforeReply { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Xml is not null && request.Method == HttpMethod.Get && !request.RequestUri!.Host.EndsWith("openai.com", StringComparison.Ordinal))
            {
                Downloads++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Xml) { Headers = { LastModified = Modified } } };
            }
            if (Limited && request.RequestUri!.AbsolutePath == "/v1/files")
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) } };
            var result = await base.SendAsync(request, token);
            if (BeforeReply is not null && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/batches")
                await BeforeReply();
            return result;
        }

        public Func<JsonElement, string>? AnswerFromInput { get; set; }
        protected override string? Answer(JsonElement body) =>
            Calls == RejectAt ? null : AnswerFromInput is not null ? AnswerFromInput(JsonElement.Parse(body.GetProperty("input").GetString()!))
                : Answers.TryDequeue(out var answer) ? answer : Text;
    }
}
