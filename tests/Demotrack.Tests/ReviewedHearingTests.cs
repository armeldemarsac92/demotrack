using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ReviewedHearingTests
{
    private const string Source = ParliamentaryHearingImport.AssembleeSource;
    private const string Key = "RINFANR5L17B0102";
    private const string DateLocator = "_Toc101@p1";
    private const string Locator = "_Toc101@p2";
    private const string DateLabel = "Mardi 15 octobre 2024";
    private static readonly DateOnly HearingDate = new(2024, 10, 15);
    private const string Holder = "Alix Personnefictive";
    private const string FirstRole = "directrice";
    private const string FirstOrg = "Conseil fictif";
    private const string SecondRole = "présidente";
    private const string SecondOrg = "Association fictive";
    private const string Label = "Mme " + Holder + ", " + FirstRole + " du " + FirstOrg + ", et " + SecondRole + " de l’" + SecondOrg;
    private static readonly string Url = AssembleeHearingConnector.OfficialReportUrl(Key).AbsoluteUri;
    private static readonly string Approval = string.Join('|', Locator, HearingSplitApproval.Successor(Holder, FirstRole, FirstOrg),
        HearingSplitApproval.Successor(Holder, SecondRole, SecondOrg));
    private static readonly RawCitation[] Citations = [new(1, DateLabel), new(2, Label)];
    private static readonly RawFact[] Raw = [new(Holder + " " + FirstRole, Citations), new(Holder + " " + SecondRole, Citations)];
    private static readonly NormalizedFact[] Facts = [new(1, "exercice", "affirme", Holder, FirstRole, FirstOrg),
        new(2, "exercice", "affirme", Holder, SecondRole, SecondOrg)];
    private static readonly PositionReview[] Witnesses =
    [
        new(FirstRole, FirstOrg, null, null, true, true, Citations, 1, Holder, "exercice", Prenom: "Alix", Nom: "Personnefictive",
            PassageTitulaire: 2, Audition: new(DateLabel, "2024-10-15"), PassageAudition: 1, Scission: [1, 2]),
        new(SecondRole, SecondOrg, null, null, true, true, Citations, 2, Holder, "exercice", Prenom: "Alix", Nom: "Personnefictive",
            PassageTitulaire: 2, Audition: new(DateLabel, "2024-10-15"), PassageAudition: 1, Scission: [1, 2])
    ];

    [Fact]
    public void SameLineRequiresAnExplicitAndCommonIndependentReview()
    {
        DocumentPublication[] Read(PositionReview[] witnesses, string? approved) =>
            HearingAdmission.Publications(Guid.NewGuid(), new string('a', 64), Guid.NewGuid(), Facts, Raw, witnesses,
                new(Key, Url, Url, [DateLocator, Locator], null), [DateLabel, Label], new DateOnly(2024, 10, 17), HearingRelease.DatedAffiliation, approved);

        Assert.Equal(2, Read(Witnesses, Approval).Length);
        Assert.Empty(Read(Witnesses, null));
        Assert.Empty(Read([Witnesses[0], Witnesses[1] with { Scission = null }], Approval));
        Assert.Empty(Read([Witnesses[0], Witnesses[1] with { Affirmee = false }], Approval));
        Assert.Empty(Read([Witnesses[0], Witnesses[1] with { Scission = [1, 3] }], Approval));
        Assert.Empty(Read(Witnesses, Approval.Replace(Locator, "another-row", StringComparison.Ordinal)));
        Assert.Empty(Read(Witnesses, Approval.Replace(HearingSplitApproval.Successor(Holder, SecondRole, SecondOrg),
            new string('b', 64), StringComparison.Ordinal)));
    }

    [PostgreSqlFact]
    public Task ReviewedSplitHasTwoReferencesUntilAProofOrIndependentAnchorChanges() => WithDatabase(async (database, db) =>
    {
        var html = $"""
            <!DOCTYPE html><html lang="fr"><head><meta charset="utf-8"></head><body>
            <div class="assnatSection1"><p>N° 102</p><p>ASSEMBLÉE NATIONALE</p><p>RAPPORT D’INFORMATION</p>
                <p>Enregistré à la Présidence de l’Assemblée nationale le 16 octobre 2024</p></div>
            <div class="assnatSection2"><h2 id="_Toc101">Liste des personnes entendues</h2><p>{DateLabel}</p><p>{Label}</p>
                <h2>Contributions écrites</h2><p>Texte hors audition.</p></div></body></html>
            """;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry($"json/document/{Key}.json").Open();
            JsonSerializer.Serialize(entry, new
            {
                document = new
                {
                    uid = Key,
                    classification = new { type = new { code = "RINF" } },
                    titres = new { titrePrincipal = "Rapport fictif" },
                    cycleDeVie = new { chrono = new { dateDepot = "2024-10-16T00:00:00.000+02:00", datePublicationWeb = "2024-11-04T21:20:00.000+01:00" } }
                }
            });
        }
        var archive = buffer.ToArray();
        using var transport = new Pages(request => request.RequestUri == AssembleeHearingConnector.CatalogueUrl
            ? new ByteArrayContent(archive) : new StringContent(html, Encoding.UTF8, "text/html"));
        using var responses = new HttpClient(new Replies(
            string.Join('\n', Raw.Select(f => JsonSerializer.Serialize(f))),
            string.Join('\n', Facts.Select(f => JsonSerializer.Serialize(f, JsonSerializerOptions.Web))),
            string.Join('\n', Witnesses.Select(w => JsonSerializer.Serialize(w with { Scission = null }, JsonSerializerOptions.Web))),
            string.Join('\n', Witnesses.Select(w => JsonSerializer.Serialize(w, JsonSerializerOptions.Web)))));
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var grant = ParliamentaryHearingImport.Authorizations(Source) + ":0:";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification",
            [grant + "Id"] = Url + "|" + DateLocator + "," + Locator,
            [grant + "Sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(html))),
            [grant + "Reference"] = "qualification-reviewed-split",
            [grant + "Destination"] = luna.Destination,
            [grant + "MayPublish"] = "true",
            [grant + "PublishFields"] = HearingRelease.DatedAffiliation
        }).Build();

        var service = new ParliamentaryHearingImport(database, configuration,
            new AssembleeHearingConnector(transport, TimeProvider.System),
            new SenatHearingObservations(transport, TimeProvider.System), new DocumentExtraction(database, luna), TimeProvider.System);
        Assert.Equal("accepted", (await service.ImportAsync(Source, "publication:2024-11-04..2024-11-04", default))!.Outcome);
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal("unverified", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'document-admission'"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        // A later review of the same line reuses both extraction stages.
        configuration[grant + "ReviewedSplit"] = Approval;
        Assert.Equal("accepted", await service.EnrichAsync(Source, default));
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        var projection = new IdentityProjection(database);
        var batches = await db.QueryAsync<(Guid Batch, long Revision)>("""
            SELECT id, revision FROM ingestion.batch WHERE source = @Source ORDER BY revision
            """, new { Source });
        foreach (var (batch, revision) in batches)
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, Source, revision), default);

        var pair = await db.QuerySingleAsync<(Guid Canonical, Guid Alias)>("SELECT canonical_id, alias_id FROM read_model.reviewed_hearing_identity");
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_pieces(@Canonical, @Alias)", new { pair.Canonical, pair.Alias }));
        Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Canonical, pair.Alias }));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT cardinality(members) FROM read_model.graph_incidence(@Canonical, 'person', 0)", new { pair.Canonical, pair.Alias }));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.hearing"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation WHERE relationship_type = 'EMPLOYED_BY'"));
        await using (var tx = await db.BeginTransactionAsync())
        {
            foreach (var person in new[] { pair.Canonical, pair.Alias })
            {
                var profile = Assert.IsType<CanonicalIdentityReads.VerifiedProfile>(await CanonicalIdentityReads.VerifiedProfileAsync(db, tx, person, default));
                Assert.Equal(pair.Canonical, profile.CanonicalId);
                Assert.Equal(2, profile.Members.Length);
                var link = JsonSerializer.SerializeToElement(Assert.Single(profile.Links), JsonSerializerOptions.Web);
                var pieces = link.GetProperty("documentaryProofs");
                Assert.Equal(2, pieces.GetArrayLength());
                Assert.Equal(2, pieces.EnumerateArray().Select(p => p.GetProperty("observationId").GetInt64()).Distinct().Count());
            }
            await tx.RollbackAsync();
        }

        // A person with the same local key at another source cannot change the split.
        var peerKey = await db.QuerySingleAsync<string>("""
            SELECT source_entity_id FROM read_model.published_identity WHERE entity_id = @Alias
            """, new { pair.Alias });
        var store = new SnapshotStore(database);
        var now = DateTimeOffset.UtcNow;
        ObservationEvidence Evidence(string key) => new(key, "/" + key, "official_record", HearingDate, []);
        ObservationSnapshot Snapshot(string source, char sha, params Observation[] observations) => new(source,
            new("fixture", "1", source, "Pièce fictive", $"https://example.test/{source}", "Licence ouverte", now, null, new string(sha, 64)),
            observations, observations.Length, 0, new Dictionary<string, int>());
        var unrelated = await store.AcceptAsync(Snapshot("fixture-unrelated", 'c',
            new PersonObservation(Evidence(peerKey), peerKey, "Alix", "Personnefictive")), default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(unrelated.BatchId!.Value, "fixture-unrelated", unrelated.Revision), default);
        await using (var tx = await db.BeginTransactionAsync())
        {
            var repository = new ReviewedHearingRepository(db, tx, default);
            Assert.Empty(await repository.LockAsync(ProjectionChange.Publication(unrelated.BatchId.Value)));
            Assert.Equal(2, (await repository.LockAsync(ProjectionChange.Anchors with { AffectedHolders = [pair.Canonical] })).Length);
            await tx.RollbackAsync();
        }

        // The dated hearing and the matching independent directory supply a
        // genuine competing anchor with the same documentary checks on both schemas.
        var (title, organization) = await db.QuerySingleAsync<(string, string)>("""
            SELECT role.title, employer.display_name FROM read_model.projected_position p
            JOIN ingestion.position_observation role ON role.observation_id = p.observation_id
            JOIN read_model.projected_identity employer ON employer.entity_id = p.organization_id
            WHERE p.person_id = @Alias
            """, new { pair.Alias });
        var register = await store.AcceptAsync(Snapshot("fixture-register", 'd',
            new PersonObservation(Evidence("holder"), "holder", "Alix", "Personnefictive"),
            new OrganizationObservation(Evidence("org"), "org", organization, "administrative_service", "public", null, [], []),
            new PositionObservation(Evidence("role"), "holder", "org", title, "administrative_assignment", "observed_current", AffiliationReference: true)), default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(register.BatchId!.Value, "fixture-register", register.Revision), default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity WHERE alias_id = @Alias", new { pair.Alias }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_independent_anchors(ARRAY[@Alias]) WHERE alias_id = @Alias", new { pair.Alias }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity"));
        Assert.Equal("ambiguous", await db.ExecuteScalarAsync<string>("""
            SELECT state FROM knowledge.identity_candidate WHERE method = 'reviewed_assembly_hearing_split'
            """));
        await store.WithdrawAsync("fixture-register", "observation", "role", default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity"));

        // An exclusion applies immediately and a restoration allows the same
        // reviewed observations to be confirmed without re-admitting the document.
        await using (var tx = await db.BeginTransactionAsync())
        {
            var exclusionId = await db.ExecuteScalarAsync<long>("""
                INSERT INTO knowledge.identity_exclusion (left_source, left_id, right_source, right_id)
                SELECT a.source, a.source_entity_id, b.source, b.source_entity_id
                FROM knowledge.identity a, knowledge.identity b
                WHERE a.id IN (@Canonical, @Alias) AND b.id IN (@Canonical, @Alias)
                  AND (a.source, a.source_entity_id) < (b.source, b.source_entity_id)
                RETURNING id
                """, new { pair.Canonical, pair.Alias }, tx);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity", transaction: tx));
            await ReviewedHearingProjection.RefreshAsync(db, tx, ProjectionChange.Anchors, "deferred_recheck", default);
            Assert.Equal("ambiguous", await db.ExecuteScalarAsync<string>("""
                SELECT state FROM knowledge.identity_candidate WHERE method = 'reviewed_assembly_hearing_split'
                """, transaction: tx));
            await db.ExecuteAsync("UPDATE knowledge.identity_exclusion SET restored_at = clock_timestamp() WHERE id = @exclusionId",
                new { exclusionId }, tx);
            await ReviewedHearingProjection.RefreshAsync(db, tx, ProjectionChange.Anchors, "deferred_recheck", default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity", transaction: tx));
            await tx.RollbackAsync();
        }

        // Both independently supported observations remain revocable, including
        // a withdrawal applied before the next projection receipt is processed.
        var keys = (await db.QueryAsync<string>("""
            SELECT external_id FROM knowledge.document_support WHERE reviewed_split_reference IS NOT NULL
            """)).ToArray();
        Assert.Equal(2, keys.Length);
        foreach (var key in keys)
        {
            await using var tx = await db.BeginTransactionAsync();
            await db.ExecuteAsync("INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@Source, 'observation', @key)",
                new { Source, key }, tx);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity", transaction: tx));
            await ReviewedHearingProjection.RefreshAsync(db, tx, ProjectionChange.Withdrawal(Source, "observation", key), "withdrawal", default);
            Assert.Equal("superseded", await db.ExecuteScalarAsync<string>("""
                SELECT state FROM knowledge.identity_candidate WHERE method = 'reviewed_assembly_hearing_split'
                """, transaction: tx));
            await tx.RollbackAsync();
        }
        await new SnapshotStore(database).WithdrawAsync(Source, "observation", keys[0], default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity"));
        Assert.True(await projection.RebuildAsync(Source, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.reviewed_hearing_identity"));
    }, qualification: false);

    private sealed class Pages(Func<HttpRequestMessage, HttpContent> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = reply(request) });
    }

    private sealed class Replies(params string[] answers) : HttpMessageHandler
    {
        private readonly Queue<string> pending = new(answers);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = LunaResponses.Model,
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = pending.Dequeue() } } } },
                    usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
                }))
            });
    }
}
