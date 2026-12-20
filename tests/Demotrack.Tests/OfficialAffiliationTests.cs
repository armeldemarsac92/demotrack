using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class OfficialAffiliationTests
{
    [Fact]
    public void ARealHearingDateAndIndependentDocumentAreRequired()
    {
        var date = new DateTime(2025, 3, 26);
        var reference = new OfficialAffiliationProjection.Witness(Guid.NewGuid(), 1, "alix exemple", "conseil", "directrice", true,
            "reference", "reference", "Annuaire fictif", "reference-sha", "https://reference.example.test", date);
        var mention = reference with
        {
            Entity = Guid.NewGuid(),
            Observation = 2,
            Reference = false,
            Source = "hearing",
            Scope = "hearing",
            Producer = "Parlement fictif",
            Sha256 = "hearing-sha",
            Url = "https://hearing.example.test"
        };
        Assert.True(reference.Corroborates(mention));
        Assert.False(reference.Corroborates(mention with { AttestedOn = null }));
        Assert.False(reference.Corroborates(mention with { Sha256 = reference.Sha256 }));
        Assert.False(reference.Corroborates(mention with { AttestedOn = date.AddDays(32) }));
    }

    [PostgreSqlFact]
    public Task HearingBeforeDirectoryReplacementPreservesItsHistoricalProofs() => CheckAffiliationAsync(concurrent: false);

    [PostgreSqlFact]
    public Task HearingAfterUnprojectedDirectoryEditionWasOmittedRecoversItsHistoricalProofs() =>
        CheckAffiliationAsync(concurrent: false, hearingAfterOmission: true, reference: "reference-second-fixture");

    [PostgreSqlFact]
    public Task ConcurrentFirstPublicationsMeetAndRecoverWithoutNewDecisions() => CheckAffiliationAsync(concurrent: true);

    [PostgreSqlFact]
    public Task UndatedReadingBeforeDatedReadingKeepsTheExactDatedProof() => CheckAffiliationAsync(concurrent: false, undatedFirst: true);

    [PostgreSqlFact]
    public Task DatedReadingBeforeUndatedReadingKeepsTheExactDatedProof() => CheckAffiliationAsync(concurrent: false, undatedFirst: false);

    private static Task CheckAffiliationAsync(bool concurrent, bool? undatedFirst = null,
        bool hearingAfterOmission = false, string reference = "reference-fixture") => WithDatabase(async (database, db) =>
    {
        const string source = ParliamentaryHearingImport.SenateSource;
        const string coverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
        const string path = "/rap/r24-999/r24-9991.html";
        const string appendixUrl = "https://www.senat.fr" + path;
        const string heading = "LISTE DES PERSONNES ENTENDUES";
        const string hearingDate = "Mercredi 26 mars 2025";
        const string label = "Mme Alix Personnefictive, directrice du Conseil fictif";
        const string role = "directrice";
        const string organization = "Conseil fictif";
        var date = new DateOnly(2025, 3, 26);
        var now = DateTimeOffset.UtcNow;
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);

        ObservationSnapshot Register(char version, DateOnly on, string title = role, string roleKey = "role",
            string status = "observed_current", bool omitHolder = false, string? competitor = null,
            bool reassigned = false)
        {
            ObservationEvidence Evidence(string key) => new(key, "/" + key, "official_record", on, []);
            var holder = omitHolder ? "successor" : "holder";
            List<Observation> rows = [
                new PersonObservation(Evidence(holder), holder, omitHolder || reassigned ? "Camille" : "Alix", "Personnefictive"),
                new OrganizationObservation(Evidence("org"), "org", organization, "administrative_service", "public", null, [], []),
                new PositionObservation(Evidence(omitHolder ? "successor-role" : roleKey), holder, "org", title,
                    "administrative_assignment", status, EffectiveTo: status == "ended" ? on : null,
                    AffiliationReference: status == "observed_current"),
                new PersonObservation(Evidence("other"), "other", "Lou", "Personnefictive"),
                new OrganizationObservation(Evidence("other-org"), "other-org", "Office fictif", "administrative_service", "public", null, [], []),
                new PositionObservation(Evidence("other-role"), "other", "other-org", "responsable", "administrative_assignment", "observed_current", AffiliationReference: true)
            ];
            if (competitor is not null)
            {
                rows.Add(new PersonObservation(Evidence(competitor), competitor, "Alix", "Personnefictive"));
                rows.Add(new PositionObservation(Evidence(competitor + "-role"), competitor, "org", role, "administrative_assignment", "observed_current", AffiliationReference: true));
            }
            var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(reference + version)));
            return new ObservationSnapshot(reference, new("directory", version.ToString(), "Annuaire fictif " + reference, "Annuaire", $"https://reference.example.test/{reference}/directory", "Licence ouverte", now.AddSeconds(version), null, sha256, now.AddSeconds(version)), rows, rows.Count, 0, new Dictionary<string, int>());
        }
        async Task<ObservationBatchAccepted> AcceptRegister(ObservationSnapshot snapshot)
        {
            var accepted = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            return ObservationBatchAccepted.Create(accepted.BatchId!.Value, reference, accepted.Revision);
        }
        async Task PublishRegister(ObservationSnapshot snapshot) => await projection.ProjectAsync(await AcceptRegister(snapshot), default);
        Task<int> Links() => db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity");
        Task<int> Decisions(string state) => db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'official_position_affiliation' AND state = @state", new { state });

        var firstEdition = Register('a', date);
        var omission = Register('b', date.AddDays(1), omitHolder: true);
        ObservationBatchAccepted? firstDirectory = null;
        if (!concurrent)
        {
            firstDirectory = await AcceptRegister(firstEdition);
            if (hearingAfterOmission)
            {
                await PublishRegister(omission);
                await projection.ProjectAsync(firstDirectory, default);
            }
            else
                await projection.ProjectAsync(firstDirectory, default);
        }
        Assert.Equal(0, await Links());

        string Document(string body) => $"""
            <!doctype html><html><head><meta charset="utf-8"><link rel="canonical" href="{coverUrl}"></head><body>
            <header><h1 class="page-title">Rapport fictif</h1><p>Rapport n° 999 (2024-2025), déposé le <time date="2025-04-05">5 avril 2025</time></p></header>
            <div class="page-content"><section class="section">{body}</section></div></body></html>
            """;
        var cover = Document($"<ul><li><a href=\"{path}#toc1\">{heading}</a></li></ul>");
        var annex = Document($"<h2><a id=\"toc1\"></a>{heading}</h2><p>{hearingDate}</p><p>{label}</p>");
        using var pages = new Pages(cover, annex, coverUrl);
        var collector = new SenatHearingObservations(pages, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await collector.ReadManualReportAsync(path, default)).Asset);
        string[] Answers(bool dated)
        {
            var proofs = dated
                ? new[] { new { passage = 1, citation = hearingDate }, new { passage = 2, citation = label } }
                : new[] { new { passage = 1, citation = label } };
            return [
                JsonSerializer.Serialize(new { fait = label, preuves = proofs }),
                JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = "Alix Personnefictive", fonction = role, organisme = organization }),
                JsonSerializer.Serialize(new { n = 1, nature = "exercice", titulaire = "Alix Personnefictive", prenom = "Alix", nom = "Personnefictive",
                    fonction = role, organisme = organization, debut = (string?)null, fin = (string?)null, affirmee = true, seule = true,
                    passageTitulaire = dated ? 2 : 1, audition = dated ? new { texte = hearingDate, valeur = "2025-03-26" } : null,
                    passageAudition = dated ? (int?)1 : null, preuves = proofs })];
        }
        bool[] readings = undatedFirst is { } firstUndated ? [!firstUndated, firstUndated] : [true];
        var answers = new Queue<string>(readings.SelectMany(Answers));
        using var responses = new HttpClient(new Replies(answers));
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        var service = new ParliamentaryHearingImport(database, config, new AssembleeHearingConnector(pages, TimeProvider.System),
            collector, new DocumentExtraction(database, luna), TimeProvider.System);
        for (var index = 0; index < readings.Length; index++)
        {
            var grant = ParliamentaryHearingImport.Authorizations(source) + $":{index}:";
            config[grant + "Id"] = appendixUrl + (readings[index] ? "|toc1@p1,toc1@p2" : "|toc1@p2");
            config[grant + "Sha256"] = asset.Document.Sha256;
            config[grant + "Reference"] = "qualification";
            config[grant + "Destination"] = luna.Destination;
            config[grant + "MayPublish"] = "true";
            config[grant + "PublishFields"] = readings[index] ? HearingRelease.DatedAffiliation : HearingRelease.Affiliation;
        }
        Assert.True(await service.CaptureAsync(source, asset, "manual_import", default));
        Assert.Equal("accepted", await service.EnrichAsync(source, default));
        var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("SELECT id, revision FROM ingestion.batch WHERE source = @source ORDER BY revision DESC LIMIT 1", new { source });
        if (!concurrent && undatedFirst is null)
        {
            var roster = Register('f', date);
            var active = await store.AcceptAsync(roster with { Source = "lobbying", Observations = [roster.Observations[0]], Received = 1 }, default);
            Assert.Equal("accepted", active.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(active.BatchId!.Value, "lobbying", active.Revision), default);
        }
        var hearingMessage = ObservationBatchAccepted.Create(batch, source, revision);
        if (concurrent)
        {
            var directory = await AcceptRegister(firstEdition);
            await Task.WhenAll(projection.ProjectAsync(hearingMessage, default), projection.ProjectAsync(directory, default));
        }
        else
            await projection.ProjectAsync(hearingMessage, default);
        if (!concurrent && undatedFirst is null)
        {
            Assert.Equal(0, await Links());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.official_hearing_affiliation_recheck"));
            Assert.True(await RegistryFollowup.RunNextAsync(database, NullLogger.Instance, default));
            Assert.Equal(0, await Links());
            Assert.True(await RegistryFollowup.RunNextAsync(database, NullLogger.Instance, default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.official_hearing_affiliation_recheck"));
        }
        Assert.Equal(1, await Links());
        Assert.Equal(1, await Decisions("confirmed"));
        var (canonical, alias) = await db.QuerySingleAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.official_affiliation_identity");
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_pieces(@canonical, @alias)", new { canonical, alias }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation p JOIN ingestion.batch b ON b.id = p.batch_id WHERE b.source = @source AND (p.effective_from IS NOT NULL OR p.effective_to IS NOT NULL)", new { source }));
        if (undatedFirst is { } undated)
        {
            var supports = (await db.QueryAsync<(string Key, long Document, bool Dated)>("""
                SELECT external_id, document_id, (approved->>'HearingOn') IS NOT NULL
                FROM knowledge.document_support WHERE source = @source ORDER BY admitted_at, external_id
                """, new { source })).ToArray();
            Assert.Equal(2, supports.Length);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(DISTINCT fact_key) FROM knowledge.document_support WHERE source = @source", new { source }));
            Assert.Equal(!undated, supports[0].Dated);
            var dated = Assert.Single(supports, s => s.Dated);
            var pieces = (await db.QueryAsync<(string Kind, long Document, long Observation, long? Support, string? Locator)>("""
                SELECT kind, document_id, observation_id, support_observation_id, locator
                FROM read_model.official_affiliation_pieces(@canonical, @alias) ORDER BY ordinal
                """, new { canonical, alias })).ToArray();
            Assert.Equal(new[] { "reference_affiliation", "reference_organization", "hearing_affiliation", "hearing_organization" }, pieces.Select(p => p.Kind));
            Assert.Equal(pieces[0].Document, pieces[1].Document);
            Assert.NotEqual(pieces[0].Document, dated.Document);
            Assert.Equal(dated.Document, pieces[2].Document);
            Assert.Equal(dated.Document, pieces[3].Document);
            Assert.Equal<long?>(pieces[2].Observation, pieces[3].Support);
            await using var api = await StartApiAsync(database);
            using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
            var profile = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{canonical}/identity");
            var sources = profile.GetProperty("links").EnumerateArray().Single().GetProperty("sources");
            Assert.Equal(4, sources.GetArrayLength());
            var organizationProof = sources[3].GetProperty("id").GetString()!;
            var locator = pieces[3].Locator!;
            await AssertPublishedProofAsync(http, organizationProof, asset.Document.Sha256, locator);
            var unrelated = organizationProof.Replace($"-via-{pieces[2].Observation}:", $"-via-{pieces[0].Observation}:", StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + unrelated)).StatusCode);
            Assert.Equal(await db.ExecuteScalarAsync<string>("SELECT locator FROM ingestion.observation WHERE id = @role", new { role = pieces[2].Observation }), pieces[3].Locator);
            Assert.Equal(date.ToDateTime(TimeOnly.MinValue), await db.ExecuteScalarAsync<DateTime>("SELECT attested_on::timestamp FROM knowledge.official_hearing_affiliation_proof WHERE observation_id = @role", new { role = pieces[2].Observation }));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.official_hearing_affiliation_proof
                WHERE source = @source AND attested_on IS NOT NULL
                """, new { source }));
            await projection.ProjectAsync(hearingMessage, default);
            Assert.Equal(1, await Links());
            Assert.Equal(1, await Decisions("confirmed"));
            await store.WithdrawAsync(source, "observation", supports[0].Key, default);
            Assert.Equal(undated ? HttpStatusCode.OK : HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + organizationProof)).StatusCode);
            Assert.Equal(undated ? 1 : 0, await Links());
            Assert.Equal(undated ? 4 : 0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_pieces(@canonical, @alias)", new { canonical, alias }));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE source = @source AND withdrawn_at IS NULL", new { source }));
            return;
        }
        var journal = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'official_position_affiliation'");
        if (concurrent)
        {
            await db.ExecuteAsync("""
                INSERT INTO knowledge.official_hearing_affiliation_recheck(name)
                SELECT DISTINCT name FROM ingestion.official_hearing_affiliation_input WHERE NOT reference
                ON CONFLICT DO NOTHING
                """);
            await OfficialAffiliationProjection.RecoverAsync(database, default);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.official_hearing_affiliation_recheck"));
            Assert.Equal(journal, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'official_position_affiliation'"));
            Assert.Equal(1, await Links());
            return;
        }
        await projection.ProjectAsync(hearingMessage, default);
        Assert.True(await projection.RebuildAsync(reference, default));
        Assert.Equal(journal, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_resolution_transition WHERE method = 'official_position_affiliation'"));
        if (!hearingAfterOmission)
            await PublishRegister(omission);

        await using var historicalApi = await StartApiAsync(database);
        using var historicalHttp = new HttpClient { BaseAddress = new Uri(historicalApi.Urls.Single()) };

        async Task AssertLinks(int expected)
        {
            Assert.Equal(expected, await Links());
            Assert.Equal(expected, await Decisions("confirmed"));
            Assert.Equal(expected == 0 ? 0 : 1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
            Assert.Equal(4 * expected, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_pieces(@canonical, @alias)", new { canonical, alias }));
        }

        async Task AssertProfiles(params (ObservationSnapshot Edition, string RoleKey)[] expected)
        {
            await AssertLinks(expected.Length);
            foreach (var route in new[] { $"/api/canonical/entities/{canonical}/identity", $"/api/persons/{canonical}/verified-identity" })
            {
                var profile = await historicalHttp.GetFromJsonAsync<JsonElement>(route);
                Assert.Equal(2, profile.GetProperty("identities").GetArrayLength());
                var links = profile.GetProperty("links").EnumerateArray().ToArray();
                Assert.Equal(expected.Length, links.Length);
                foreach (var (edition, roleKey) in expected)
                {
                    var link = Assert.Single(links, link => link.GetProperty("sources")[0].GetProperty("sha256").GetString() == edition.Document.Sha256);
                    Assert.Equal("official_position_affiliation", link.GetProperty("method").GetString());
                    Assert.Equal(new[] { "reference_affiliation", "reference_organization", "hearing_affiliation", "hearing_organization" },
                        link.GetProperty("documentaryProofs").EnumerateArray().Select(piece => piece.GetProperty("kind").GetString()));
                    var pieces = link.GetProperty("sources").EnumerateArray().ToArray();
                    Assert.Equal(new[] { edition.Document.Sha256, edition.Document.Sha256, asset.Document.Sha256, asset.Document.Sha256 },
                        pieces.Select(piece => piece.GetProperty("sha256").GetString()));
                    Assert.Equal("/" + roleKey, pieces[0].GetProperty("locator").GetString());
                    Assert.Equal("/org", pieces[1].GetProperty("locator").GetString());
                    if (route.StartsWith("/api/canonical/", StringComparison.Ordinal))
                        foreach (var piece in pieces)
                            await AssertPublishedProofAsync(historicalHttp, piece.GetProperty("id").GetString(), piece.GetProperty("sha256").GetString()!, piece.GetProperty("locator").GetString()!);
                }
            }
        }

        async Task AssertHidden(string kind, long revision, string key)
        {
            var id = CanonicalReads.Reference(kind, reference, revision, key);
            Assert.NotNull(id);
            Assert.Equal(HttpStatusCode.NotFound, (await historicalHttp.GetAsync("/api/canonical/sources/" + id)).StatusCode);
        }

        // Only the corroborated historical pieces of an omitted holder stay visible.
        var first = (firstEdition, "role");
        var firstRevision = firstDirectory!.Revision;
        await AssertProfiles(first);
        Assert.Equal(HttpStatusCode.OK, (await historicalHttp.GetAsync($"/api/persons/{canonical}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await historicalHttp.GetAsync($"/api/canonical/entities/{canonical}")).StatusCode);
        await AssertHidden("position", firstRevision, "other-role");

        var second = (Register('c', date.AddDays(2), roleKey: "nearby-role", competitor: "homonym"), "nearby-role");
        var competing = await AcceptRegister(second.Item1);
        Assert.Equal(0, await Links());
        Assert.Equal(1, await Decisions("confirmed")); // Await the actual projection before reassessment.
        await projection.ProjectAsync(competing, default);
        Assert.Equal(0, await Links());
        Assert.Equal(3, await Decisions("ambiguous"));
        await store.WithdrawAsync(reference, "observation", "homonym", default);
        await AssertLinks(2);

        var third = (Register('d', date.AddDays(3), roleKey: "corrected-role"), "corrected-role");
        var corrected = await AcceptRegister(third.Item1);
        await projection.ProjectAsync(corrected, default);
        await AssertLinks(3);

        // Later observations outside the date window never add a new corroboration.
        await PublishRegister(Register('e', date.AddDays(40), roleKey: "corrected-role", competitor: "late-homonym"));
        await AssertLinks(3);
        await PublishRegister(Register('f', date.AddDays(41), "autre fonction", "new-role"));
        await AssertLinks(3);
        await PublishRegister(Register('g', date.AddDays(42), "autre fonction", "new-role", status: "ended"));
        await AssertLinks(3);
        await PublishRegister(Register('h', date.AddDays(43), omitHolder: true));
        await AssertProfiles(first, second, third);

        // A contradictory correction explicitly invalidates its old role while preserving the independent observations.
        var correction = Register('i', date.AddDays(44), "fonction rectifiée", "replacement-role", status: "ended");
        if (hearingAfterOmission)
            correction = correction with { Observations = correction.Observations.Take(3).ToArray(), Received = 3 };
        var instruction = new PositionCorrection(reference, correction.Document.Sha256, "corrected-role", "replacement-role", "rectification officielle fictive");
        var replaced = Register('i', date.AddDays(44), roleKey: instruction.ObsoleteKey, status: "ended").Observations[2];
        Assert.Throws<InvalidDataException>(() => PositionHistory.Validate(correction with
        {
            Corrections = [instruction],
            Observations = [.. correction.Observations, replaced]
        }, "", streamed: false));
        if (hearingAfterOmission)
        {
            await PublishRegister(correction);
            await AssertLinks(3);
            var configKey = "Canonical:PositionCorrections:0:";
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [configKey + "Source"] = reference,
                [configKey + "DocumentSha256"] = correction.Document.Sha256,
                [configKey + "ObsoleteKey"] = instruction.ObsoleteKey,
                [configKey + "ReplacementKey"] = instruction.ReplacementKey,
                [configKey + "Reference"] = instruction.Reference
            }).Build();
            store = new SnapshotStore(database, configuration);
        }
        var correctedEdition = hearingAfterOmission ? correction : correction with { Corrections = [instruction] };
        await PublishRegister(correctedEdition);
        Assert.Equal("unchanged", (await store.AcceptAsync(correctedEdition, default)).Outcome);
        await PublishRegister(Register('j', date.AddDays(45), omitHolder: true));
        await AssertProfiles(first, second);
        await AssertHidden("position", corrected.Revision, "corrected-role");
        await AssertHidden("organization", corrected.Revision, "org");

        await store.WithdrawAsync(reference, "observation", "role", default);
        await AssertProfiles(second);
        if (!hearingAfterOmission)
        {
            var reassignment = Register('k', date.AddDays(47), roleKey: "reassigned", reassigned: true);
            await PublishRegister(reassignment with
            {
                Document = reassignment.Document with { WithdrawalAliases = ["conflicting-holder"] }
            });
            await AssertLinks(0);
            await PublishRegister(Register('l', date.AddDays(48), omitHolder: true));
            await AssertLinks(0);
            await store.WithdrawAsync(reference, "document", "conflicting-holder", default);
            await AssertLinks(1);
        }
        await AssertHidden("position", firstRevision, "role");
        await AssertHidden("organization", firstRevision, "org");

        Assert.True(await projection.RebuildAsync(reference, default));
        Assert.True(await projection.RebuildAsync(source, default));
        await AssertProfiles(second);
        await store.WithdrawAsync(reference, "observation", "nearby-role", default);
        await AssertLinks(0);
        await AssertHidden("position", competing.Revision, "nearby-role");
        await AssertHidden("organization", competing.Revision, "org");
        Assert.Equal(HttpStatusCode.NotFound, (await historicalHttp.GetAsync($"/api/canonical/entities/{canonical}/identity")).StatusCode);
        foreach (var member in new[] { canonical, alias })
            Assert.Equal(HttpStatusCode.NotFound, (await historicalHttp.GetAsync($"/api/persons/{member}/verified-identity")).StatusCode);

        await store.WithdrawAsync(source, "document", coverUrl, default);
        Assert.True(await projection.RebuildAsync(reference, default));
        await AssertLinks(0);
    }, qualification: false);

    private sealed class Pages(string cover, string annex, string coverUrl) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(request.RequestUri!.AbsoluteUri == coverUrl ? cover : annex, Encoding.UTF8, "text/html") });
    }

    private sealed class Replies(Queue<string> answers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = LunaResponses.Model,
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = answers.Dequeue() } } } },
                    usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
                }))
            });
    }
}
