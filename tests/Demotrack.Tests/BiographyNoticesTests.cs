using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    private const string Holder = "Camille Exemple";
    private const string Passage = "Camille Exemple a exercé comme directrice au Conseil fictif de juin 2021 à août 2022.";
    private static readonly string Hash = new('a', 64);
    private static readonly DateTimeOffset Acquired = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Source = EcologieBiographyConnector.Source;
    private const string Reference = "notice-exemple";
    private const string Url = "https://www.ecologie.gouv.fr/notice-exemple";

    [Fact]
    public void BiographyCatalogExposesTheManualAndScheduledWork()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=qualification");
        IConfiguration config = new ConfigurationManager();
        var registrations = new ServiceCollection();
        registrations.AddSingleton(dataSource);
        registrations.AddSingleton(config);
        registrations.AddSingleton(TimeProvider.System);
        registrations.AddHttpClient();
        SourceCatalog.RegisterDocumentBatches(registrations, config);
        using var services = registrations.BuildServiceProvider();
        var documents = services.GetServices<DocumentBatchSource>().Select(adapter => adapter.Source).ToArray();
        string[] expected = [JorfConnector.Source, HatvpConnector.Source, EthicsConnector.Source, BodaccMandates.Source,
            Source, BercyBiographyConnector.Source, .. HearingSource.BuiltIn.Select(s => s.Source),
            .. ProfessionalPublisher.BuiltIn.Select(p => p.Source)];
        Assert.Equal(expected.Order(), documents.Order());
        Assert.True(SourceCatalog.Get(BiographyConnector.Source).AcceptsArchive);
        Assert.True(SourceCatalog.SupportsImport(BiographyConnector.Source));
        Assert.NotNull(EnrichmentCatalog.Find(Source));
        Assert.NotNull(EnrichmentCatalog.Find(BercyBiographyConnector.Source));
        Assert.Equal(TimeSpan.FromDays(7), CanonicalWorker.EnabledSchedules(config).Single(s => s.Source == Source).Interval);
        Assert.Equal(TimeSpan.FromDays(1), CanonicalWorker.EnabledSchedules(config).Single(s => s.Source == BercyBiographyConnector.Source).Interval);
        Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(config), s => s.Source == BiographyConnector.Source);
        config[BodaccAdministration.Authorizations + ":0:MayUpload"] = "true";
        Assert.Contains(EnrichmentCatalog.Scheduled(config), job => job.Kind == "biography-manifest");
        config["Sync:Sources:biographies"] = "true";
        Assert.DoesNotContain(EnrichmentCatalog.Scheduled(config), job => job.Kind == "biography-manifest");
        Assert.Equal(TimeSpan.FromDays(30), CanonicalWorker.EnabledSchedules(config).Single(s => s.Source == BiographyConnector.Source).Interval);
    }

    [Fact]
    public void CareerAndAppointmentEvidenceHaveDistinctAdmissionContracts()
    {
        var input = new BiographyNoticeInput(Reference, Hash, Holder, "Parcours", [0, 1], "2026-10-25",
            [Holder, Passage], "grant", "destination", new("Institution fictive", "Licence ouverte"), [], Hash);
        var citation = new RawCitation(2, Passage);
        var raw = new[] { new RawFact(Passage, [citation]) };
        var exercise = new NormalizedFact(1, "exercice", "affirme", Holder, "directrice", "Conseil fictif",
            Debut: new("juin 2021", "2021-06"), Fin: new("août 2022", "2022-08"));
        var career = BiographyNotices.Ecologie.Contract;
        var appointment = BiographyNotices.Bercy.Contract;
        var proposal = Assert.Single(BiographyPositionVerification.Proposals(input, [exercise], raw, career));
        Assert.Equal(BiographyPositionNature.Exercise, proposal.Nature);
        Assert.Empty(BiographyPositionVerification.Proposals(input, [exercise], raw, appointment));
        Assert.True(career.Accepts([]));
        Assert.False(appointment.Accepts([]));

        const string nomination = "Camille Exemple est nommée directrice du Conseil fictif à compter du 1 juin 2021.";
        var evidence = new RawCitation(2, nomination);
        var dated = exercise with { Nature = "nomination", Date = new("1 juin 2021", "2021-06-01"), Debut = null, Fin = null };
        var admitted = Assert.Single(BiographyPositionVerification.Proposals(input with { Passages = [Holder, nomination] },
            [dated], [new(nomination, [evidence])], appointment));
        Assert.Equal(BiographyPositionNature.Appointment, admitted.Nature);
        Assert.True(appointment.Accepts([new(admitted, admitted.Start!.Valeur, null, [evidence])]));
        Assert.False(appointment.Accepts([new(admitted, null, null, [evidence])]));
    }

    [PostgreSqlFact]
    public Task CollectionUsesSharedDocumentReadingAndReplaysWithoutSubmittingAgain() => WithDatabase(async (database, db) =>
    {
        var capture = new BiographyCaptureNotice(Reference, Document(Reference, Url), "2026-10-25", Holder,
            "Parcours professionnel", [Holder, Passage], [0, 1]);
        var chapter = BiographyCapture.Authorizations + ":0:";
        var settings = new ConfigurationManager();
        Assert.Equal("transfer-pending", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            [capture], [], 1, Hash, Acquired, default)).Outcome);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        settings[chapter + "Id"] = Source + ":" + Reference;
        settings[chapter + "Sha256"] = Hash;
        settings[chapter + "Destination"] = DocumentExtraction.Digest("Global:qualification");
        settings[chapter + "Reference"] = "synthetic-grant";
        settings[chapter + "MayPublish"] = "true";
        settings[chapter + "MayUpload"] = "true";
        settings[chapter + "Passages:0"] = "1";
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            [capture], [], 1, Hash, Acquired.AddMinutes(1), default)).Outcome);
        var replies = new string[]
        {
            JsonSerializer.Serialize(new { fait = Passage, preuves = new[] { new { passage = 2, citation = Passage } } }),
            """{"n":1,"nature":"exercice","modalite":"affirme","titulaire":"Camille Exemple","fonction":"directrice","organisme":"Conseil fictif","debut":{"texte":"juin 2021","valeur":"2021-06"},"fin":{"texte":"août 2022","valeur":"2022-08"}}""",
            JsonSerializer.Serialize(new { n = 1, titulaire = Holder, nature = "exercice", fonction = "directrice", organisme = "Conseil fictif",
                debut = new { texte = "juin 2021", valeur = "2021-06" }, fin = new { texte = "août 2022", valeur = "2022-08" },
                affirmee = true, seule = true, preuves = new[] { new { passage = 2, citation = Passage } } })
        };
        var result = await ResumeWithRepliesAsync(database, settings, BiographyNotices.Ecologie, replies);
        Assert.Equal("accepted", result?.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        Assert.Equal(("month", "month", "2026-10-25"), await db.QuerySingleAsync<(string, string, string)>("""
            SELECT p.effective_from_precision, p.effective_to_precision, o.observed_on::text
            FROM ingestion.public_observation o JOIN ingestion.position_observation p ON p.observation_id = o.id
            """));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE title = 'directrice'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.biography_approval"));
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await using var app = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var listed = Assert.Single((await http.GetFromJsonAsync<JsonElement>("/api/sources")).GetProperty("items").EnumerateArray());
        var documentPath = "/api/sources/" + listed.GetProperty("id").GetString();
        Assert.Equal(Url, (await http.GetFromJsonAsync<JsonElement>(documentPath)).GetProperty("url").GetString());
        var edge = await db.QuerySingleAsync<(long Id, Guid Person)>("SELECT edge_id, from_id FROM read_model.graph_edge");
        var evidencePath = $"/api/canonical/graph/edges/{edge.Id}/evidence?rootId={edge.Person}";
        var proof = (await http.GetFromJsonAsync<JsonElement>(evidencePath)).GetProperty("proof");
        Assert.Equal("Parcours professionnel, élément 1", proof.GetProperty("locator").GetString());
        Assert.Equal(Hash, proof.GetProperty("documentSha256").GetString());
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
        var replay = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", replay?.Outcome);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(database).WithdrawAsync(Source, "document", Url, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(documentPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(evidencePath)).StatusCode);
        Assert.True(await projection.RebuildAsync(Source, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
    });

    [PostgreSqlFact]
    public Task IndependentNoticesProgressWhenAnotherTransferOrAnswerIsPending() => WithDatabase(async (database, db) =>
    {
        var settings = new ConfigurationManager();
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var unknown = Notice("notice-unknown", "Morgan Exemple", 'b');
        const string unapproved = "Information fictive hors transfert";
        var authorized = Notice("notice-authorized", Holder, 'a') with { Passages = [Holder, Passage, unapproved], Numbers = [0, 1, 2] };
        var later = Notice("notice-later", "Alex Exemple", 'c');
        var notices = new[] { unknown, authorized, later };
        Authorize(unknown, 0);
        Authorize(authorized, 1);

        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            notices, [], notices.Length, Hash, Acquired, default)).Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.document WHERE url = @Url)", later.Document));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT jsonb_array_length(analysis_input->'Passages') FROM ingestion.document WHERE url = @Url", authorized.Document));

        // The first line is refused; the second notice still has three independent answers.
        var projection = new IdentityProjection(database);
        await Publish(await ResumeWithNoticeRepliesAsync(database, settings, BiographyNotices.Ecologie,
            [(unknown, [null]), (authorized, ExerciseReplies(authorized))]), "accepted", 1);
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = @source", new { source = Source }));
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt WHERE status = 'retryable_failure'"));
        Assert.False(await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT FROM knowledge.document_analysis_attempt WHERE request_json LIKE '%' || @holder || '%'
                OR request_json LIKE '%' || @unapproved || '%')
            """, new { holder = later.Subject, unapproved }));

        // Recollecting the same bytes does not create another pending capture or paid envelope.
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie, notices, [], notices.Length, Hash,
            Acquired.AddMinutes(1), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        await Publish(await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
            new DocumentExtraction(database, null), default), "unchanged", 1);
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        // The rejected notice keeps its publication rights but loses upload permission.
        // A newly granted notice can progress while compatible prior answers are reused.
        settings[BiographyCapture.Authorizations + ":0:MayUpload"] = "false";
        Authorize(later, 2);
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            notices, [], notices.Length, Hash, Acquired.AddMinutes(2), default)).Outcome);
        await Publish(await ResumeWithRepliesAsync(database, settings, BiographyNotices.Ecologie, ExerciseReplies(later)), "accepted", 2);
        Assert.Equal(7, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = @source", new { source = Source }));

        BiographyCaptureNotice Notice(string id, string holder, char digest) => new(id,
            Document(id, $"https://www.ecologie.gouv.fr/{id}") with { Title = holder, Sha256 = new string(digest, 64) },
            "2026-10-25", holder, "Parcours professionnel", [holder, $"{holder} a exercé comme directrice au Conseil fictif de juin 2021 à août 2022."], [0, 1]);

        void Authorize(BiographyCaptureNotice notice, int ordinal)
        {
            var chapter = BiographyCapture.Authorizations + $":{ordinal}:";
            settings[chapter + "Id"] = Source + ":" + notice.Id;
            settings[chapter + "Sha256"] = notice.Document.Sha256;
            settings[chapter + "Destination"] = DocumentExtraction.Digest("Global:qualification");
            settings[chapter + "Reference"] = "synthetic-grant-" + ordinal;
            settings[chapter + "MayPublish"] = "true";
            settings[chapter + "MayUpload"] = "true";
            settings[chapter + "Passages:0"] = "1";
        }

        async Task Publish(SnapshotResult? result, string outcome, int count)
        {
            Assert.Equal(outcome, result?.Outcome);
            if (result?.BatchId is { } batch && result.Outcome == "accepted")
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, Source, result.Revision), default);
            Assert.Equal(count, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE title = 'directrice'"));
        }
    });

    [PostgreSqlFact]
    public async Task CareerNoticeEditionsKeepDisjointPeriodsUntilExplicitEpisodeCorrection()
    {
        foreach (var delayed in new[] { false, true })
            await WithDatabase(async (database, db) =>
            {
                var settings = ReadingSettings();
                var projection = new IdentityProjection(database);
                const string locator = "Parcours professionnel, élément 1";
                var first = (Start: "2010", End: "2012", Sha: Hash);
                var second = (Start: "2020", End: "2022", Sha: new string('b', 64));
                var corrected = (Start: "2010", End: "2013", Sha: new string('c', 64));

                var original = await PublishExercise(database, settings, first, 0);
                await projection.ProjectAsync(original, default);
                var person = await db.QuerySingleAsync<Guid>("SELECT person_id FROM read_model.position");
                await using var api = await StartApiAsync(database);
                using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
                var firstProof = CanonicalReads.Reference("position", Source, original.Revision, ExerciseKey(first.Start, first.End));
                await AssertEpisodes(first);

                var next = await PublishExercise(database, settings, second, 1);
                var secondProof = CanonicalReads.Reference("position", Source, next.Revision, ExerciseKey(second.Start, second.End));
                if (!delayed)
                {
                    await projection.ProjectAsync(next, default);
                    await AssertEpisodes(first, second);
                    await AssertPublishedProofAsync(http, firstProof, first.Sha, locator);
                    // This edition precedes the cited rectification. A changed
                    // end date alone does not establish a replacement.
                    await projection.ProjectAsync(await PublishExercise(database, settings, corrected, 2), default);
                    await AssertEpisodes(first, second);
                }

                CorrectFirstExercise(settings, corrected.Sha);
                var replacement = await PublishExercise(database, settings, corrected, 2);
                Assert.Equal(settings["Canonical:PositionCorrections:0:Reference"], await db.QuerySingleAsync<string>("""
                    SELECT corrections->0->>'Reference' FROM ingestion.position_snapshot WHERE corrections <> '[]'::jsonb
                    """));
                await projection.ProjectAsync(replacement, default);
                if (delayed)
                    await projection.ProjectAsync(next, default);
                await AssertEpisodes(corrected, second);
                await AssertPublishedProofAsync(http, secondProof, second.Sha, locator);
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + firstProof)).StatusCode);

                // Re-read the same bytes and deliver the same receipts without another provider call.
                await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false");
                var replay = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie,
                    new DocumentExtraction(database, null), default);
                Assert.Equal("unchanged", replay?.Outcome);
                // Nine extraction steps plus two independent comparisons per unconfigured renewal.
                Assert.Equal(delayed ? 11 : 13, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
                await projection.ProjectAsync(next, default);
                await projection.ProjectAsync(replacement, default);
                Assert.True(await projection.RebuildAsync(Source, default));
                await AssertEpisodes(corrected, second);
                await AssertPublishedProofAsync(http, secondProof, second.Sha, locator);

                var store = new SnapshotStore(database);
                if (delayed)
                {
                    await store.WithdrawAsync(Source, "document", corrected.Sha, default);
                    await AssertEpisodes(second);
                    Assert.True(await projection.RebuildAsync(Source, default));
                    await AssertEpisodes(second);
                    Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation"));
                    await AssertPublishedProofAsync(http, secondProof, second.Sha, locator);
                }
                else
                {
                    await store.WithdrawAsync(Source, "observation", ExerciseKey(second.Start, second.End), default);
                    await AssertEpisodes(corrected);
                    Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + secondProof)).StatusCode);
                    Assert.True(await projection.RebuildAsync(Source, default));
                    await AssertEpisodes(corrected);
                }

                async Task AssertEpisodes(params (string Start, string End, string Sha)[] expected)
                {
                    var timeline = (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/chronology"))
                        .GetProperty("items").EnumerateArray().OrderBy(row => row.GetProperty("effectiveFrom").GetString())
                        .ThenBy(row => row.GetProperty("effectiveTo").GetString()).ToArray();
                    var legacy = (await http.GetFromJsonAsync<JsonElement>($"/api/persons/{person}"))
                        .GetProperty("positions").EnumerateArray().OrderBy(row => row.GetProperty("startDate").GetString())
                        .ThenBy(row => row.GetProperty("endDate").GetString()).ToArray();
                    Assert.Equal(expected.Length, timeline.Length);
                    Assert.Equal(expected.Length, legacy.Length);
                    for (var i = 0; i < expected.Length; i++)
                    {
                        var (start, end, sha) = expected[i];
                        Assert.Equal(start, timeline[i].GetProperty("effectiveFrom").GetString());
                        Assert.Equal(end, timeline[i].GetProperty("effectiveTo").GetString());
                        Assert.Equal("year", timeline[i].GetProperty("effectiveFromPrecision").GetString());
                        Assert.Equal("year", timeline[i].GetProperty("effectiveToPrecision").GetString());
                        var reference = timeline[i].GetProperty("sourceReference").GetString()!;
                        await AssertPublishedProofAsync(http, reference, sha, locator);
                        Assert.Equal(start, legacy[i].GetProperty("startDate").GetString());
                        Assert.Equal(end, legacy[i].GetProperty("endDate").GetString());
                        var proof = Assert.Single(legacy[i].GetProperty("sources").EnumerateArray());
                        Assert.Equal(reference, proof.GetProperty("sourceReference").GetString());
                        Assert.Equal(sha, proof.GetProperty("sha256").GetString());
                    }
                }
            });
    }

    [PostgreSqlFact]
    public async Task WithdrawnExerciseCannotBeRepublishedByAnEarlyOrLateCorrection()
    {
        foreach (var removed in new[] { "2013", "2012" })
            await WithDatabase(async (database, db) =>
            {
                var settings = ReadingSettings();
                var projection = new IdentityProjection(database);
                var revised = (Start: "2010", End: "2013", Sha: new string('c', 64));
                await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);
                await projection.ProjectAsync(await PublishExercise(database, settings, ("2020", "2022", new string('b', 64)), 1), default);
                if (removed == "2013")
                    await projection.ProjectAsync(await PublishExercise(database, settings, revised, 2), default);

                await new SnapshotStore(database).WithdrawAsync(Source, "observation", ExerciseKey("2010", removed), default);
                CorrectFirstExercise(settings, revised.Sha);
                await projection.ProjectAsync(await PublishExercise(database, settings, revised, 2), default);
                Assert.Equal(new[] { "2020-01-01" }, await db.QueryAsync<string>("SELECT effective_from::text FROM read_model.position"));
                Assert.True(await projection.RebuildAsync(Source, default));
                Assert.Equal(new[] { "2020-01-01" }, await db.QueryAsync<string>("SELECT effective_from::text FROM read_model.position"));
                Assert.Equal(removed == "2013" ? 13 : 11, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            });
    }

    [PostgreSqlFact]
    public Task UncorroboratedCareerCorrectionDoesNotBlockIndependentExercises() =>
        UncorroboratedCareerCorrection(BiographyNotices.Ecologie, reverse: false);

    [PostgreSqlFact]
    public Task UncorroboratedCareerCorrectionDoesNotBlockIndependentExercisesForAnotherProducer() =>
        UncorroboratedCareerCorrection(BiographyNotices.Ecologie with
        {
            Publication = new("career-fixture", "https://example.test/notices", BiographyEpisodeAnchor.CareerEntry),
            Corroborate = null
        }, reverse: true);

    private static Task UncorroboratedCareerCorrection(BiographyNotices.ReadingAdapter adapter, bool reverse) => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var source = adapter.Source;
        var projection = new IdentityProjection(database);
        var original = Notice(Reference, Holder, Hash, ("2010", "2012"));
        var challenged = Notice(Reference, Holder, new string('b', 64), ("2010", "2013"), ("2020", "2022"));
        var other = Notice("notice-independent", "Morgan Exemple", new string('c', 64), ("2015", "2018"));
        var confirmed = Notice(Reference, Holder, new string('d', 64), ("2010", "2013"));
        BiographyCaptureNotice[] approved = [original, challenged, other, confirmed];
        for (var i = 0; i < approved.Length; i++)
        {
            var notice = approved[i];
            Permit(settings, notice.Id, notice.Document.Sha256, i, source);
        }
        settings[BiographyCapture.Authorizations + ":1:Passages:1"] = "2";
        var first = await Publish([original], [(original, ExerciseReplies(original, "2010", "2010", "2012", "2012"))], 0);
        await AssertEpisodes(("2010", "2012", Hash));
        var firstProof = CanonicalReads.Reference("position", source, first.Revision, ExerciseKey("2010", "2012"));

        CorrectFirstExercise(settings, challenged.Document.Sha256, source);
        var replacementReplies = ExerciseReplies(challenged, "2010", "2010", "2013", "2013");
        var independentReplies = ExerciseReplies(challenged, "2020", "2020", "2022", "2022", index: 2);
        var challengedReplies = new[] { replacementReplies[0] + "\n" + independentReplies[0],
            replacementReplies[1] + "\n" + independentReplies[1], independentReplies[2] };
        var otherReplies = ExerciseReplies(other, "2015", "2015", "2018", "2018");
        var notices = reverse ? new[] { other, challenged } : [challenged, other];
        var next = await Publish(notices, [(challenged, challengedReplies), (other, otherReplies)], 1);
        var pending = await db.QuerySingleAsync<(string Reason, string Reference, string ObsoleteKey, string ReplacementKey, long Previous, int Answers)>("""
            SELECT reason, correction->>'Reference', correction->>'ObsoleteKey', correction->>'ReplacementKey',
                obsolete_observation_id, cardinality(attempts)
            FROM knowledge.position_correction_review WHERE state = 'pending'
            """);
        Assert.Equal("replacement-unverified", pending.Reason);
        Assert.Equal(settings["Canonical:PositionCorrections:0:Reference"], pending.Reference);
        Assert.Equal(ExerciseKey("2010", "2012"), pending.ObsoleteKey);
        Assert.Equal(ExerciseKey("2010", "2013"), pending.ReplacementKey);
        Assert.True(pending.Previous > 0);
        Assert.Equal(3, pending.Answers);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_snapshot WHERE corrections <> '[]'::jsonb"));
        var attemptCount = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        Assert.Equal("unchanged", (await BiographyCapture.StageAsync(database, settings, adapter, notices, [], 2,
            new string('b', 64), Acquired.AddMinutes(2), default)).Outcome);
        Assert.Null(await BiographyNotices.ResumeAsync(database, settings, adapter, new DocumentExtraction(database, null), default));
        settings["Canonical:PositionCorrections:0:Reference"] = "Précision sur le rectificatif en attente";
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter, notices, [], 2,
            new string('b', 64), Acquired.AddMinutes(2), default)).Outcome);
        Assert.Equal("unchanged", (await BiographyNotices.ResumeAsync(database, settings, adapter, new DocumentExtraction(database, null), default))?.Outcome);
        Assert.Equal(attemptCount, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await AssertEpisodes(("2010", "2012", Hash), ("2015", "2018", other.Document.Sha256), ("2020", "2022", challenged.Document.Sha256));
        await using var api = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var independentProof = CanonicalReads.Reference("position", source, next.Revision, ExerciseKey("2020", "2022"));
        var otherProof = CanonicalReads.Reference("position", source, next.Revision, ExerciseKey("2015", "2018", other.Id));
        const string firstLocator = "Parcours professionnel, élément 1";
        await AssertPublishedProofAsync(http, firstProof, Hash, firstLocator);
        await AssertPublishedProofAsync(http, independentProof, challenged.Document.Sha256, "Parcours professionnel, élément 2");
        await AssertPublishedProofAsync(http, otherProof, other.Document.Sha256, firstLocator);
        var unverifiedProof = CanonicalReads.Reference("position", source, next.Revision, ExerciseKey("2010", "2013"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + unverifiedProof)).StatusCode);

        await AssertApiEpisodes("2010", [("2010", "2012"), ("2020", "2022")]);
        await AssertApiEpisodes("2015", [("2015", "2018")]);

        CorrectFirstExercise(settings, confirmed.Document.Sha256, source);
        var replacement = await Publish([confirmed], [(confirmed, ExerciseReplies(confirmed, "2010", "2010", "2013", "2013"))], 2);
        var replacementProof = CanonicalReads.Reference("position", source, replacement.Revision, ExerciseKey("2010", "2013"));
        await AssertEpisodes(("2010", "2013", confirmed.Document.Sha256), ("2015", "2018", other.Document.Sha256), ("2020", "2022", challenged.Document.Sha256));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + firstProof)).StatusCode);
        await AssertPublishedProofAsync(http, replacementProof, confirmed.Document.Sha256, firstLocator);
        await AssertPublishedProofAsync(http, independentProof, challenged.Document.Sha256, "Parcours professionnel, élément 2");
        await AssertPublishedProofAsync(http, otherProof, other.Document.Sha256, firstLocator);

        var attempts = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt");
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_correction_review WHERE state = 'confirmed'"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.position_correction_review WHERE state = 'pending'"));
        Assert.True(await projection.RebuildAsync(source, default));
        await AssertEpisodes(("2010", "2013", confirmed.Document.Sha256), ("2015", "2018", other.Document.Sha256), ("2020", "2022", challenged.Document.Sha256));

        await AssertApiEpisodes("2010", [("2010", "2013"), ("2020", "2022")]);
        await AssertApiEpisodes("2015", [("2015", "2018")]);

        // The former edition can be replayed after the replacement without restoring the obsolete exercise.
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter, [original], [], 1,
            new string('e', 64), Acquired.AddMinutes(4), default)).Outcome);
        var old = await BiographyNotices.ResumeAsync(database, settings, adapter, new DocumentExtraction(database, null), default);
        Assert.NotNull(old);
        if (old.BatchId is { } oldBatch && old.Outcome == "accepted")
            await projection.ProjectAsync(ObservationBatchAccepted.Create(oldBatch, source, old.Revision), default);
        Assert.Equal(attempts, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await AssertEpisodes(("2010", "2013", confirmed.Document.Sha256), ("2015", "2018", other.Document.Sha256), ("2020", "2022", challenged.Document.Sha256));
        Assert.True(await projection.RebuildAsync(source, default));
        await AssertApiEpisodes("2010", [("2010", "2013"), ("2020", "2022")]);

        async Task AssertApiEpisodes(string year, (string? Start, string? End)[] expected)
        {
            var person = await db.QuerySingleAsync<Guid>("SELECT person_id FROM read_model.position WHERE effective_from = @day::date",
                new { day = year + "-01-01" });
            var chronology = (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}/chronology"))
                .GetProperty("items").EnumerateArray().Select(p => (p.GetProperty("effectiveFrom").GetString(), p.GetProperty("effectiveTo").GetString())).OrderBy(p => p.Item1);
            var legacy = (await http.GetFromJsonAsync<JsonElement>($"/api/persons/{person}"))
                .GetProperty("positions").EnumerateArray().Select(p => (p.GetProperty("startDate").GetString(), p.GetProperty("endDate").GetString())).OrderBy(p => p.Item1);
            Assert.Equal(expected, chronology);
            Assert.Equal(expected, legacy);
        }

        BiographyCaptureNotice Notice(string id, string holder, string sha, params (string Start, string End)[] episodes) => new(id,
            Document(id, $"https://example.test/{id}") with { Id = id + ":" + sha, Title = holder, Sha256 = sha },
            "2026-10-25", holder, "Parcours professionnel",
            [holder, .. episodes.Select(e => $"{holder} a exercé comme directrice au Conseil fictif de {e.Start} à {e.End}.")],
            Enumerable.Range(0, episodes.Length + 1).ToArray());

        async Task<SnapshotResult> Publish(BiographyCaptureNotice[] notices,
            (BiographyCaptureNotice Notice, string?[] Answers)[] replies, int edition)
        {
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, adapter, notices, [], notices.Length,
                new string((char)('a' + edition), 64), Acquired.AddMinutes(edition), default)).Outcome);
            var result = await ResumeWithNoticeRepliesAsync(database, settings, adapter, replies);
            Assert.Equal("accepted", result?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, source, result.Revision), default);
            return result;
        }

        async Task AssertEpisodes(params (string Start, string End, string Sha)[] expected) =>
            Assert.Equal(expected.Select(e => (e.Start + "-01-01", e.End + "-01-01", e.Sha)),
                await db.QueryAsync<(string, string, string)>("""
                    SELECT p.effective_from::text, p.effective_to::text, d.sha256 FROM read_model.position p
                    JOIN ingestion.observation_document l USING (observation_id) JOIN ingestion.document d ON d.id = l.document_id
                    ORDER BY p.effective_from
                    """));
    });

    [PostgreSqlFact]
    public Task CorrectionForAnotherHolderLeavesBothNoticesAdmissible() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);
        const string id = "notice-challenged";
        const string holder = "Morgan Exemple";
        var sha = new string('b', 64);
        var challenged = new BiographyCaptureNotice(id, Document(id, $"https://example.test/{id}") with { Sha256 = sha, Title = holder },
            "2026-10-25", holder, "Parcours professionnel",
            [holder, $"{holder} a exercé comme directrice au Conseil fictif de 2010 à 2013.",
                $"{holder} a exercé comme directrice au Conseil fictif de 2020 à 2022."], [0, 1, 2]);
        var independent = new BiographyCaptureNotice(Reference, Document(Reference, Url) with { Sha256 = new string('c', 64) },
            "2026-10-25", Holder, "Parcours professionnel", [Holder, $"{Holder} a exercé comme directrice au Conseil fictif de 2015 à 2018."], [0, 1]);
        Permit(settings, id, sha, 1, Source);
        settings[BiographyCapture.Authorizations + ":1:Passages:1"] = "2";
        Permit(settings, Reference, independent.Document.Sha256, 2, Source);
        CorrectFirstExercise(settings, sha);
        settings["Canonical:PositionCorrections:0:ReplacementKey"] = ExerciseKey("2010", "2013", id);
        var first = ExerciseReplies(challenged, "2010", "2010", "2013", "2013");
        var second = ExerciseReplies(challenged, "2020", "2020", "2022", "2022", index: 2);
        var third = ExerciseReplies(independent, "2015", "2015", "2018", "2018");
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            [challenged, independent], [], 2, sha, Acquired.AddMinutes(1), default)).Outcome);
        var result = await ResumeWithNoticeRepliesAsync(database, settings, BiographyNotices.Ecologie,
            [(challenged, first.Zip(second, (a, b) => a + "\n" + b).ToArray()), (independent, [.. third, "", ""])]);
        Assert.Equal("accepted", result?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        Assert.Equal("incompatible-exercise", await db.QuerySingleAsync<string>("SELECT reason FROM knowledge.position_correction_review"));
        Assert.Equal(new[] { "2012-01-01", "2018-01-01", "2022-01-01" },
            await db.QueryAsync<string>("SELECT effective_to::text FROM read_model.position ORDER BY effective_from"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_snapshot WHERE corrections <> '[]'::jsonb"));
    });

    [PostgreSqlFact]
    public Task CorrectionCannotReviveAWithdrawnSpellingOfTheOldExercise() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);
        await new SnapshotStore(database).WithdrawAsync(Source, "observation", ExerciseKey("2010", "2012"), default);
        var sha = new string('b', 64);
        CorrectFirstExercise(settings, sha);
        Permit(settings, Reference, sha, 1, Source);
        settings[BiographyCapture.Authorizations + ":1:Passages:1"] = "2";
        var notice = new BiographyCaptureNotice(Reference, Document(Reference, Url) with { Sha256 = sha },
            "2026-10-25", Holder, "Parcours professionnel",
            [Holder, $"{Holder} a exercé comme directrice au Conseil fictif de 2010 à 2013.",
                $"{Holder} a exercé comme Directrice au Conseil fictif de 2010 à 2012."], [0, 1, 2]);
        var replacement = ExerciseReplies(notice, "2010", "2010", "2013", "2013");
        var variant = ExerciseReplies(notice, "2010", "2010", "2012", "2012", index: 2, title: "Directrice");
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            [notice], [], 1, sha, Acquired.AddMinutes(1), default)).Outcome);
        var result = await ResumeWithRepliesAsync(database, settings, BiographyNotices.Ecologie,
            replacement.Zip(variant, (a, b) => a + "\n" + b).ToArray());
        Assert.Equal("accepted", result?.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision), default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.True(await projection.RebuildAsync(Source, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
    });

    [PostgreSqlFact]
    public Task TypographicCorrectionKeepsItsConfirmedDecisionOnReplay() => WithDatabase(async (database, db) =>
    {
        var settings = ReadingSettings();
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", Hash), 0), default);
        var sha = new string('c', 64);
        CorrectFirstExercise(settings, sha);
        settings["Canonical:PositionCorrections:0:ReplacementKey"] = ExerciseKey("2010", "2012", title: "Directrice");
        await projection.ProjectAsync(await PublishExercise(database, settings, ("2010", "2012", sha), 1, "Directrice"), default);
        Assert.Equal("Directrice", await db.QuerySingleAsync<string>("SELECT title FROM read_model.position"));

        // Exercise the admission again against the same recorded inputs.
        await db.ExecuteAsync("UPDATE ingestion.biography_capture SET completed = false WHERE source = @source", new { source = Source });
        var result = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Ecologie, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", result?.Outcome);
        Assert.Equal("confirmed", await db.QuerySingleAsync<string>("SELECT state FROM knowledge.position_correction_review"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        Assert.Equal(6, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
    });

    private static ConfigurationManager ReadingSettings() => new()
    {
        ["Canonical:DocumentAnalysis:Region"] = "Global",
        ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
    };

    private static void CorrectFirstExercise(IConfiguration settings, string sha, string source = Source)
    {
        const string prefix = "Canonical:PositionCorrections:0:";
        settings[prefix + "Source"] = source;
        settings[prefix + "DocumentSha256"] = sha;
        settings[prefix + "ObsoleteKey"] = ExerciseKey("2010", "2012");
        settings[prefix + "ReplacementKey"] = ExerciseKey("2010", "2013");
        settings[prefix + "Reference"] = "Rectificatif public de la période 2010 à 2012, élément 1";
    }

    private static async Task<ObservationBatchAccepted> PublishExercise(NpgsqlDataSource database, IConfiguration settings,
        (string Start, string End, string Sha) episode, int ordinal, string title = "directrice")
    {
        Permit(settings, Reference, episode.Sha, ordinal, Source);
        var document = Document(Reference, Url) with { Id = Reference + ":" + episode.Sha, Sha256 = episode.Sha };
        var capture = new BiographyCaptureNotice(Reference, document, "2026-10-25", Holder,
            "Parcours professionnel", [Holder, $"{Holder} a exercé comme {title} au Conseil fictif de {episode.Start} à {episode.End}."], [0, 1]);
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Ecologie,
            [capture], [], 1, episode.Sha, Acquired.AddMinutes(ordinal), default)).Outcome);
        // An explicit abstention covers each earlier exercise. A blank answer would
        // instead leave a supplemental question queued for the next edition.
        var previous = new[] { (Start: "2010", End: "2012"), (Start: "2020", End: "2022") };
        var comparison = string.Join('\n', previous.Take(ordinal).Select((prior, index) =>
            JsonSerializer.Serialize(new PositionRelationJudgment(index + 1, null, Holder, true, "incertitude", [],
                null, null, null, null, null, null, null, null,
                [new(1, Holder), new(2, capture.Passages[1])],
                [new(1, Holder), new(2, $"{Holder} a exercé comme directrice au Conseil fictif de {prior.Start} à {prior.End}.")]),
                JsonSerializerOptions.Web)));
        var result = await ResumeWithRepliesAsync(database, settings, BiographyNotices.Ecologie,
            [.. ExerciseReplies(capture, episode.Start, episode.Start, episode.End, episode.End, title: title), comparison, comparison]);
        Assert.Equal("accepted", result?.Outcome);
        return ObservationBatchAccepted.Create(result!.BatchId!.Value, Source, result.Revision);
    }

    private static string ExerciseKey(string start, string? end, string id = Reference, string title = "directrice") => "biographies:position:" + id + ":" + BiographyValues.Digest(new
    {
        Title = title,
        Organization = "Conseil fictif",
        Start = start,
        End = end
    })[..32];

    private static string[] ExerciseReplies(BiographyCaptureNotice notice, string startText = "juin 2021", string start = "2021-06",
        string endText = "août 2022", string end = "2022-08", int index = 1, string title = "directrice")
    {
        var passage = notice.Passages[index];
        var evidence = new[] { new { passage = index + 1, citation = passage } };
        var debut = new { texte = startText, valeur = start };
        var fin = new { texte = endText, valeur = end };
        return [
            JsonSerializer.Serialize(new { fait = passage, preuves = evidence }),
            JsonSerializer.Serialize(new { n = index, nature = "exercice", modalite = "affirme", titulaire = notice.Subject,
                fonction = title, organisme = "Conseil fictif", debut, fin }),
            JsonSerializer.Serialize(new { n = index, nature = "exercice", titulaire = notice.Subject, fonction = title,
                organisme = "Conseil fictif", debut, fin, affirmee = true, seule = true, preuves = evidence })
        ];
    }

    [PostgreSqlFact]
    public Task FormerPermalinkBlocksAdmissionEvenBeforeTheFirstAuthorization() => WithDatabase(async (database, db) =>
    {
        const string source = BercyBiographyConnector.Source;
        const string id = "bercy-nomination-42";
        const string oldUrl = "https://presse.economie.gouv.fr/annonce-exemple/";
        var first = new BiographyCaptureNotice(id, Document(id, oldUrl), null, null, "RSS", [Holder, Passage], [0, 1]);
        var settings = new ConfigurationManager();
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy, [first], [], 1, Hash, Acquired, default);
        await new SnapshotStore(database).WithdrawAsync(source, "document", oldUrl.TrimEnd('/'), default);
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        Permit(settings, id, Hash, 0);
        var moved = first with { Document = Document(id, "https://presse.economie.gouv.fr/annonce-renommee/") };
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy, [moved], [], 1, Hash, Acquired.AddHours(1), default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
    });

    [PostgreSqlFact]
    public Task BiographyWithdrawalWhilePendingDoesNotSubmitTheReading() => WithDatabase(async (database, db) =>
    {
        const string source = BercyBiographyConnector.Source;
        const string id = "bercy-nomination-42";
        var settings = new ConfigurationManager();
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        Permit(settings, id, Hash, 0);
        var capture = new BiographyCaptureNotice(id, Document(id, Url), null, null, "RSS", [Holder, Passage], [0, 1]);
        Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy, [capture], [], 1,
            Hash, Acquired, default)).Outcome);
        await new SnapshotStore(database).WithdrawAsync(source, "observation", $"biographies:position:{id}:nomination", default);
        var result = await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, new DocumentExtraction(database, null), default);
        Assert.Equal("unchanged", result?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT completed FROM ingestion.biography_capture WHERE source = @source", new { source }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
    });

    [PostgreSqlFact]
    public Task ManifestKeepsAcceptedNoticesAndWithdrawsExplicitlyGoneDocuments() => WithDatabase(async (database, db) =>
    {
        const string source = BiographyConnector.Source;
        var first = Profile("notice-a", "https://www.ecologie.gouv.fr/notice-a");
        var second = Profile("notice-b", "https://www.elysee.fr/notice-b");
        var accepted = await BiographyManifest.AcceptAsync(database, new([first, second], 2), Acquired, default);
        Assert.Equal("accepted", accepted.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        var omitted = await BiographyManifest.AcceptAsync(database, new([second], 1), Acquired.AddMinutes(1), default);
        if (omitted.BatchId is { } batch && omitted.Outcome == "accepted")
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, source, omitted.Revision), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        var removed = await BiographyManifest.AcceptAsync(database, new([second], 2) { Gone = [first.Document.Url] },
            Acquired.AddMinutes(2), default);
        if (removed.BatchId is { } latest && removed.Outcome == "accepted")
            await projection.ProjectAsync(ObservationBatchAccepted.Create(latest, source, removed.Revision), default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
    });

    [PostgreSqlFact]
    public Task ReissuedNoticeKeepsItsPublishedProofLinksUntilCorrectionOrWithdrawal() => WithDatabase(async (database, db) =>
    {
        const string source = BiographyConnector.Source;
        var first = Profile("notice-a", Url);
        var second = Profile("notice-b", "https://www.elysee.fr/notice-b");
        var projection = new IdentityProjection(database);
        await PublishAsync(first, second, 0);
        var references = (await db.QueryAsync<(string Kind, string Key)>("""
            SELECT o.kind, o.external_id FROM ingestion.observation o
            JOIN ingestion.observation_document l ON l.observation_id = o.id
            JOIN ingestion.document d ON d.id = l.document_id WHERE d.url = @Url
            UNION ALL
            SELECT 'edge-' || e.edge_id, o.external_id FROM read_model.graph_edge e
            JOIN ingestion.observation o ON o.id = e.observation_id
            JOIN ingestion.observation_document l ON l.observation_id = o.id
            JOIN ingestion.document d ON d.id = l.document_id WHERE d.url = @Url
            """, new { Url })).Select(p => "/api/canonical/sources/" + CanonicalReads.Reference(p.Kind, source, 1, p.Key)).ToArray();
        Assert.Equal(4, references.Length);
        await using var api = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        foreach (var path in references)
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(path)).StatusCode);

        var revised = second with { Document = second.Document with { Sha256 = new string('b', 64) } };
        await PublishAsync(first, revised, 1);
        Assert.True(await projection.RebuildAsync(source, default));
        foreach (var path in references)
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(path)).StatusCode);

        await PublishAsync(first with { Positions = [first.Positions[0] with { StartsAt = "2021-08" }] }, revised, 2);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(references.Single(p => p.Contains(":position:")))).StatusCode);
        await new SnapshotStore(database).WithdrawAsync(source, "document", Url, default);
        foreach (var path in references)
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);

        async Task PublishAsync(BiographyProfile a, BiographyProfile b, int minute)
        {
            var result = await BiographyManifest.AcceptAsync(database, new([a, b], 2), Acquired.AddMinutes(minute), default);
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task LessPreciseEditionKeepsTheSupportingNotice() => WithDatabase(async (database, db) =>
    {
        var first = Profile("notice-a", Url);
        var lessPrecise = first with
        {
            Document = first.Document with { Sha256 = new string('b', 64) },
            Positions = [first.Positions.Single() with { StartsAt = "2021" }]
        };
        var accepted = await BiographyManifest.AcceptAsync(database, new([first], 1), Acquired, default);
        Assert.Equal("accepted", accepted.Outcome);
        var result = await BiographyManifest.AcceptAsync(database, new([lessPrecise], 1), Acquired.AddDays(1), default);
        Assert.Equal("accepted", result.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, BiographyConnector.Source, result.Revision), default);
        Assert.Equal(("2021-06-01", "month", Hash), await db.QuerySingleAsync<(string, string, string)>("""
            SELECT p.effective_from::text, p.effective_from_precision, d.sha256
            FROM read_model.position published JOIN ingestion.position_observation p USING (observation_id)
            JOIN ingestion.observation_document l USING (observation_id)
            JOIN ingestion.document d ON d.id = l.document_id
            """));
    });

    [PostgreSqlFact]
    public Task CoarserDatesDoNotMergeDifferentManifestPositions() => WithDatabase(async (database, db) =>
    {
        var first = Profile("notice-a", Url);
        var other = first with
        {
            Document = first.Document with { Sha256 = new string('b', 64) },
            Positions = [first.Positions.Single() with { Id = "nouvelle-fonction", Locator = "Paragraphe 2", StartsAt = "2021", EndsAt = "2022" }]
        };
        await BiographyManifest.AcceptAsync(database, new([first], 1), Acquired, default);
        var result = await BiographyManifest.AcceptAsync(database, new([other], 1), Acquired.AddDays(1), default);
        await new IdentityProjection(database).ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value,
            BiographyConnector.Source, result.Revision), default);
        Assert.Equal(new[] { "month", "year" }, await db.QueryAsync<string>("""
            SELECT d.effective_from_precision FROM read_model.position JOIN ingestion.position_observation d USING (observation_id) ORDER BY 1
            """));
    });

    [PostgreSqlFact]
    public Task ManifestCanReturnToAnEarlierEdition() => WithDatabase(async (database, db) =>
    {
        var first = Profile("notice-a", Url);
        var corrected = first with
        {
            Document = first.Document with { Sha256 = new string('b', 64) },
            Positions = [first.Positions.Single() with { EndsAt = "2023-08" }]
        };
        var projection = new IdentityProjection(database);
        var now = Acquired;
        foreach (var profile in new[] { first, corrected, first })
        {
            var result = await BiographyManifest.AcceptAsync(database, new([profile], 1), now, default);
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, BiographyConnector.Source, result.Revision), default);
            now = now.AddDays(1);
        }
        Assert.Equal("unchanged", (await BiographyManifest.AcceptAsync(database, new([first], 1), now, default)).Outcome);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        Assert.Equal("2022-08-01", await db.QuerySingleAsync<string>("SELECT effective_to::text FROM read_model.position"));
    });

    [PostgreSqlFact]
    public Task BercyKeepsThePublicationKeyAcrossACorrectedDateAndPermalink() => WithDatabase(async (database, db) =>
    {
        const string source = BercyBiographyConnector.Source;
        const string id = "bercy-nomination-42";
        const string pendingUrl = "https://presse.economie.gouv.fr/annonce-exemple/";
        const string oldUrl = "https://presse.economie.gouv.fr/nomination-exemple/";
        const string newUrl = "https://presse.economie.gouv.fr/nomination-exemple-corrigee/";
        var settings = new ConfigurationManager();
        settings["Canonical:DocumentAnalysis:Region"] = "Global";
        settings["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var projection = new IdentityProjection(database);

        var pending = new BiographyCaptureNotice(id, Document(id, pendingUrl), null, null, "RSS", [Holder, Passage], [0, 1]);
        Assert.Equal("transfer-pending", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy,
            [pending], [], 1, Hash, Acquired.AddDays(-1), default)).Outcome);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));

        async Task<SnapshotResult> Publish(string url, string hash, string dayText, string day, int ordinal, string holder = Holder)
        {
            Permit(settings, id, hash, ordinal);
            var title = "Nomination de " + holder;
            var paragraph = $"{holder} est nommée directrice du Conseil fictif à compter du {dayText}.";
            var document = Document(id, url) with { Sha256 = hash, Title = title };
            var capture = new BiographyCaptureNotice(id, document, null, null, "RSS", [title, paragraph], [0, 1]);
            Assert.Equal("analysis-queued", (await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy, [capture], [], 1,
                hash, Acquired.AddMinutes(ordinal), default)).Outcome);
            var evidence = new[] { new { passage = 2, citation = paragraph } };
            var date = new { texte = dayText, valeur = day };
            var replies = new string[]
            {
                JsonSerializer.Serialize(new { fait = paragraph, preuves = evidence }),
                JsonSerializer.Serialize(new { n = 1, nature = "nomination", modalite = "affirme", titulaire = holder,
                    fonction = "directrice", organisme = "Conseil fictif", date }),
                JsonSerializer.Serialize(new { n = 1, titulaire = holder, nature = "nomination", fonction = "directrice",
                    organisme = "Conseil fictif", debut = date, fin = (object?)null, affirmee = true, seule = true, preuves = evidence })
            };
            var result = await ResumeWithRepliesAsync(database, settings, BiographyNotices.Bercy, replies);
            Assert.Equal("accepted", result?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result!.BatchId!.Value, source, result.Revision), default);
            return result;
        }

        await Publish(oldUrl, Hash, "1 juin 2021", "2021-06-01", 0);
        var key = await db.ExecuteScalarAsync<string>("SELECT external_id FROM read_model.projected_position");
        var superseded = new string('e', 64);
        Permit(settings, id, superseded, 4);
        var delayed = pending with { Document = Document(id, oldUrl) with { Sha256 = superseded } };
        await BiographyCapture.StageAsync(database, settings, BiographyNotices.Bercy, [delayed], [], 1, superseded,
            Acquired.AddSeconds(30), default);
        var previousId = await db.QuerySingleAsync<long>("SELECT id FROM ingestion.document WHERE sha256 = @superseded", new { superseded });
        settings[BiographyCapture.Authorizations + ":4:MayPublish"] = "false";
        await Publish(newUrl, new string('b', 64), "1 juillet 2021", "2021-07-01", 1);
        settings[BiographyCapture.Authorizations + ":4:MayPublish"] = "true";
        Assert.Empty(await BiographyCapture.AllowedAsync(db, settings, source, [previousId], default));
        Assert.Null(await BiographyNotices.ResumeAsync(database, settings, BiographyNotices.Bercy, new DocumentExtraction(database, null), default));
        Assert.Equal((key, "2021-07-01"), await db.QuerySingleAsync<(string, string)>("""
            SELECT projected.external_id, p.effective_from::text FROM read_model.projected_position projected
            JOIN ingestion.position_observation p USING (observation_id)
            """));
        await Publish(newUrl, new string('c', 64), "1 juillet 2021", "2021-07-01", 2, "Lou Exemple");
        Assert.NotEqual(key, await db.QuerySingleAsync<string>("SELECT external_id FROM read_model.projected_position"));
        await Publish(newUrl, new string('d', 64), "1 juillet 2021", "2021-07-01", 3);
        await projection.RebuildAsync(source, default);
        Assert.Equal(key, await db.QuerySingleAsync<string>("SELECT external_id FROM read_model.projected_position"));
        await new SnapshotStore(database).WithdrawAsync(source, "document", pendingUrl, default);
        await projection.RebuildAsync(source, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
    });

    [PostgreSqlFact]
    public Task AuxiliaryProofWithdrawalKeepsTheBiographicalPosition() => WithDatabase(async (database, db) =>
    {
        const string source = BiographyConnector.Source;
        var profile = Profile("notice-with-attachment", Url);
        var act = Document("historical-act", "https://travail-emploi.gouv.fr/act.pdf#page=1") with
        { Id = "bulletin-travail:act", Sha256 = new string('b', 64) };
        var deposit = Document("deposit", "https://journal-officiel-datadila.opendatasoft.com/record/deposit") with
        { Id = "comptes-associations:deposit", Sha256 = new string('c', 64) };
        var position = profile.Positions[0] with
        {
            OrganizationAttestation = new BiographyOrganizationAttestation("123456782", [
                new(act, "Page 1", "official-act")
                { Support = new("bulletin-travail", OrganizationSupportKind.EpisodeOrganization) },
                new(deposit, "$.fields", "administrative", ObservedOrganizationOn: "2022-01-01")
                { Support = new("comptes-associations", OrganizationSupportKind.Identifier, "123456782") }
            ])
        };
        var accepted = await BiographyManifest.AcceptAsync(database, new([profile with { Positions = [position] }], 1), Acquired, default);
        Assert.Equal("accepted", accepted.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.biography_attachment"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = '123456782'"));
        await using var app = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var catalogue = (await http.GetFromJsonAsync<JsonElement>("/api/sources")).GetProperty("items").EnumerateArray().ToArray();
        var actKey = catalogue.Single(item => item.GetProperty("url").GetString() == act.Url).GetProperty("id").GetString();
        Assert.Contains(catalogue, item => item.GetProperty("url").GetString() == deposit.Url);
        var edge = await db.QuerySingleAsync<(long Id, Guid Person, Guid Office)>("SELECT edge_id, from_id, to_id FROM read_model.graph_edge");
        async Task<string[]> RoleReferences()
        {
            var page = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{edge.Person}/positions");
            var role = Assert.Single(page.GetProperty("items").EnumerateArray());
            return role.GetProperty("otherReferences").Deserialize<string[]>()!;
        }

        async Task<string[]> Identifiers()
        {
            var employer = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{edge.Office}");
            return employer.GetProperty("registryIdentifiers").Deserialize<string[]>()!;
        }

        Assert.Equal(["siren:123456782"], await Identifiers());
        Assert.Contains(act.Url, await RoleReferences());
        var evidencePath = $"/api/canonical/graph/edges/{edge.Id}/evidence?rootId={edge.Person}";
        var proof = (await http.GetFromJsonAsync<JsonElement>(evidencePath)).GetProperty("proof");
        Assert.Contains(proof.GetProperty("otherReferences").EnumerateArray(), item => item.GetString() == act.Url);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/sources/" + actKey)).StatusCode);
        await new SnapshotStore(database).WithdrawAsync("bulletin-travail", "document", actKey!, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.biography_attachment"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = '123456782'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/sources/" + actKey)).StatusCode);
        Assert.Empty(await Identifiers());
        var remaining = await RoleReferences();
        Assert.DoesNotContain(act.Url, remaining);
        Assert.Contains(deposit.Url, remaining);
        proof = (await http.GetFromJsonAsync<JsonElement>(evidencePath)).GetProperty("proof");
        Assert.DoesNotContain(proof.GetProperty("otherReferences").EnumerateArray(), item => item.GetString() == act.Url);
        await projection.RebuildAsync(source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = '123456782'"));
    });

    [PostgreSqlFact]
    public Task AllRequiredIndependentSupportsMustRemainAvailable() => WithDatabase(async (database, db) =>
    {
        const string siren = "123456782";
        const string source = BiographyConnector.Source;
        var profile = Profile("notice-with-three-supports", Url);
        var identifier = new BiographyOrganizationEvidence(Document("record", "https://example.test/record") with
        { Sha256 = new string('b', 64) }, "Ligne 1", "administrative")
        { Support = new("registry-fixture", OrganizationSupportKind.Identifier, siren) };
        var affiliation = new BiographyOrganizationEvidence(Document("record", "https://example.test/affiliation") with
        { Id = "independent-record", Sha256 = new string('c', 64) }, "Page 1", "official-act")
        { Support = new("act-fixture", OrganizationSupportKind.EpisodeOrganization) };
        var confirmation = new BiographyOrganizationEvidence(Document("confirmation", "https://example.test/confirmation") with
        { Sha256 = new string('d', 64) }, "Page 2", "official-act")
        {
            Support = new("confirmation-fixture", OrganizationSupportKind.EpisodeOrganization)
            { RecordWideWithdrawal = true, WithdrawalSources = ["correction-fixture"] }
        };
        var attestation = new BiographyOrganizationAttestation(siren, [identifier, affiliation, confirmation]);
        Assert.False((attestation with
        {
            Sources = [identifier, affiliation with
            { Support = new("registry-fixture", OrganizationSupportKind.EpisodeOrganization) }]
        }).IsEligible());
        Assert.False((attestation with
        {
            Sources = [identifier, affiliation with
            { Support = new("act-fixture", OrganizationSupportKind.Identifier | OrganizationSupportKind.EpisodeOrganization, "732829320") }]
        }).IsEligible());
        var position = profile.Positions[0] with { OrganizationAttestation = attestation };
        var accepted = await BiographyManifest.AcceptAsync(database, new([profile with { Positions = [position] }], 1), Acquired, default);
        Assert.Equal("accepted", accepted.Outcome);
        var projection = new IdentityProjection(database);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.biography_attachment"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = @siren", new { siren }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.organization_observation WHERE cardinality(registry_identifiers) > 0"));
        await db.ExecuteAsync("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
            SELECT source, external_id, 'old-edition', producer, title, url, license, collected_at, repeat('e', 64)
            FROM ingestion.document WHERE source = 'confirmation-fixture'
            """);
        await new SnapshotStore(database).WithdrawAsync("correction-fixture", "observation", new string('e', 64), default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.biography_attachment"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = @siren", new { siren }));
        Assert.Equal("withdrawn", await db.ExecuteScalarAsync<string>("""
            SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'entreprises' AND request_key = @siren
            """, new { siren }));
        await projection.RebuildAsync(source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_siren WHERE siren = @siren", new { siren }));
    });

    private static void Permit(IConfiguration settings, string id, string hash, int ordinal, string source = BercyBiographyConnector.Source)
    {
        var chapter = BiographyCapture.Authorizations + ":" + ordinal + ":";
        settings[chapter + "Id"] = source + ":" + id;
        settings[chapter + "Sha256"] = hash;
        settings[chapter + "Destination"] = DocumentExtraction.Digest("Global:qualification");
        settings[chapter + "Reference"] = "synthetic-grant";
        settings[chapter + "MayPublish"] = "true";
        settings[chapter + "MayUpload"] = "true";
        settings[chapter + "Passages:0"] = "1";
    }

    private static BiographyProfile Profile(string id, string url) => new(id, "Camille", "Exemple", Document(id, url), null,
        [new("directrice", "board", "Conseil fictif", "Organisation", "Directrice", "private", "2021-06", "2022-08", "Paragraphe 1")]);

    private static SourceDocument Document(string id, string url) => new(id + ":" + Hash, "Institution fictive", "Notices", id, url,
        Holder, Acquired.ToString("O"), "2026-09-11", "", "Licence ouverte Etalab 2.0", Hash);

    private static Task<SnapshotResult?> ResumeWithRepliesAsync(NpgsqlDataSource database, IConfiguration settings,
        BiographyNotices.ReadingAdapter adapter, string?[] replies, IHttpClientFactory? clients = null, TimeProvider? clock = null) =>
        ResumeWithBatchAsync(database, settings, adapter, new BatchReplies(replies), replies.Length, clients, clock);

    internal static Task<SnapshotResult?> ResumeWithNoticeRepliesAsync(NpgsqlDataSource database, IConfiguration settings,
        BiographyNotices.ReadingAdapter adapter, (BiographyCaptureNotice Notice, string?[] Answers)[] replies,
        TimeProvider? clock = null)
    {
        var queues = replies.Select(r => (r.Notice, Answers: new Queue<string?>(r.Answers))).ToArray();
        var provider = new BatchReplies(body =>
        {
            using var input = JsonDocument.Parse(body.GetProperty("input").GetString()!);
            var question = input.RootElement;
            // A batch can contain different reading stages for several notices.
            // Choose each answer using only the current notice's passages.
            var passages = question.ValueKind == JsonValueKind.Object
                ? question.GetProperty("passages").EnumerateArray().Select(p => p.GetString())
                : question.EnumerateArray().SelectMany(p => p.TryGetProperty("texte", out var text)
                    ? new[] { text.GetString() } : p.GetProperty("citations").EnumerateArray().Select(c => c.GetString()));
            return queues.Single(q => q.Notice.Passages.Skip(1).Intersect(passages).Any()).Answers.Dequeue();
        });
        return ResumeWithBatchAsync(database, settings, adapter, provider, replies.Sum(r => r.Answers.Length), clock: clock);
    }

    private static async Task<SnapshotResult?> ResumeWithBatchAsync(NpgsqlDataSource database, IConfiguration settings,
        BiographyNotices.ReadingAdapter adapter, BatchReplies replies, int limit,
        IHttpClientFactory? clients = null, TimeProvider? clock = null)
    {
        using var provider = new HttpClient(replies);
        var luna = new LunaResponses(provider, "test", "qualification", false);
        var extraction = new DocumentExtraction(database, limit == 0 ? null : luna);
        var source = BiographyNotices.BatchSource(database, settings, adapter, clients, clock);
        SnapshotResult? result = null;
        while (true)
        {
            var current = await source.Resume(extraction, default);
            if (current?.Outcome == "accepted" || result?.Outcome != "accepted" && current is not null)
                result = current;
            if (replies.Calls >= limit)
                return result;
            if (!await BatchReplies.DrainAsync(database, luna, source) && current?.Outcome != "accepted")
                return result;
        }
    }
}
