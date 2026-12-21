using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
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

public sealed class HearingReaderTests
{
    private const string Date = "Mercredi 26 mars 2025";
    private const string Label = "Mme Alix Personnefictive, directrice du Conseil fictif";
    private const string Role = "directrice";
    private const string Organization = "Conseil fictif";

    internal static ParliamentaryHearingImport Service(NpgsqlDataSource database, IConfiguration config,
        AssembleeHearingConnector assembly, SenatHearingObservations senate, DocumentExtraction extraction, TimeProvider clock,
        bool otherProducer = false)
    {
        var windows = new HearingCollectionWindows(database);
        HearingReader[] readers = [new AssembleeHearingReader(assembly, windows, clock),
            new SenateHearingReader(senate, new SenateHearingAnalysisEnrichment(database))];
        if (otherProducer)
            readers = readers.Select(reader => new OtherProducer(reader)).ToArray();
        return new(database, config, readers, windows, extraction, clock);
    }

    internal static Task<string> DrainEnrichmentAsync(NpgsqlDataSource database, IConfiguration config, LunaResponses luna,
        ParliamentaryHearingImport service, string source)
    {
        var adapter = HearingSource.BuiltIn.Single(candidate => source == candidate.Source || source == "other-" + candidate.Source);
        return DrainEnrichmentAsync(database, luna, ParliamentaryHearingImport.BatchSource(config, adapter with { Source = source }),
            () => service.EnrichAsync(source, default));
    }

    internal static async Task<string> DrainEnrichmentAsync(NpgsqlDataSource database, LunaResponses luna,
        DocumentBatchSource source, Func<Task<string>> enrich)
    {
        for (var pass = 0; pass < 10; pass++)
        {
            var outcome = await enrich();
            if (!await BatchReplies.DrainAsync(database, luna, source))
                return outcome;
        }
        throw new InvalidOperationException("Reprise des lots sans convergence.");
    }

    // Reuse a supported format under a different producer key. The proof and
    // transport stay identical so only a dependency on the key can change the result.
    private sealed class OtherProducer(HearingReader reader) : HearingReader(reader.Adapter with { Source = "other-" + reader.Adapter.Source })
    {
        internal override HearingSearchCursor InitialCursor => reader.InitialCursor;
        internal override int PagesPerAttempt => reader.PagesPerAttempt;
        internal override Task<HearingCollection> CollectAsync(string selector, bool scheduled, CancellationToken token) =>
            reader.CollectAsync(selector, scheduled, token);
        internal override Task<HearingAsset?> RefreshAsync(HearingEditionReference reference, CancellationToken token) =>
            reader.RefreshAsync(reference, token);
        internal override Task<HearingReading?> PrepareReadingAsync(HearingAsset asset, ObservationDocument edition,
            string grant, HearingPassage[] passages, CancellationToken token) =>
            reader.PrepareReadingAsync(asset, edition, grant, passages, token);
        internal override Task<HearingEvidence> ReadEvidenceAsync(HearingEditionReference reference, HearingReference? hearing,
            ReportPage? page, CancellationToken token) => reader.ReadEvidenceAsync(reference, hearing, page, token);
        internal override Task<HearingSearchPage> SearchAsync(HearingSearchQuery query, HearingSearchCursor cursor,
            CancellationToken token) => reader.SearchAsync(query, cursor, token);
    }

    [Fact]
    public void AdditionalProducerUsesExistingCatalogAndProofContracts()
    {
        var reader = new FixtureHearingReader("qualification-hearings");
        var catalog = SourceCatalog.Hearings(reader.Adapter);
        Assert.True(catalog.AcceptsArchive);
        Assert.True(catalog.ValidArchive!("fixture"));
        Assert.False(catalog.ValidArchive!("archive"));
        Assert.Equal(reader.Adapter.Source, EnrichmentCatalog.Hearing(reader.Adapter).Kind);
        Assert.Equal(reader.Adapter.SearchKind, EnrichmentCatalog.HearingSearch(reader.Adapter).Kind);
        var asset = reader.First;
        var proof = new HearingAnnexProof(asset.Scope, asset.Document.Url, asset.Cover, ["toc1@p1", "toc1@p2"], asset.DepositedOn);
        Assert.True(proof.Matches(catalog.HearingProof, asset.Document.Url, asset.Document.Sha256, asset.OriginalDocument!, [Date, Label]));
        Assert.False(proof.Matches(catalog.HearingProof, asset.Document.Url, asset.Document.Sha256, asset.OriginalDocument!, [Date, "Texte altéré"]));
    }

    [PostgreSqlFact]
    public Task AdditionalProducerUsesSharedCollectionSearchAdmissionAndRetraction() => WithDatabase(async (database, db) =>
    {
        var producer = FixtureHearingReader.Registration("qualification-hearings");
        var other = FixtureHearingReader.Registration("other-qualification-hearings");
        var source = producer.Source;
        var kind = producer.SearchKind;
        var proofs = new[] { new { passage = 1, citation = Date }, new { passage = 2, citation = Label } };
        using var replies = new BatchReplies(
            JsonSerializer.Serialize(new { fait = Label, preuves = proofs }),
            JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = "Alix Personnefictive", fonction = Role, organisme = Organization }),
            JsonSerializer.Serialize(new
            {
                n = 1,
                nature = "exercice",
                titulaire = "Alix Personnefictive",
                prenom = "Alix",
                nom = "Personnefictive",
                fonction = Role,
                organisme = Organization,
                debut = (string?)null,
                fin = (string?)null,
                affirmee = true,
                seule = true,
                passageTitulaire = 2,
                audition = new { texte = Date, valeur = "2025-03-26" },
                passageAudition = 1,
                preuves = proofs
            }));
        using var ai = new HttpClient(replies);
        var luna = new LunaResponses(ai, "test", "qualification", false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(database);
        services.AddSingleton(new DocumentExtraction(database, luna));
        var adapter = SourceCatalog.Hearings(producer);
        adapter.Register(services);
        SourceCatalog.Hearings(other).Register(services);
        await using var provider = services.BuildServiceProvider();
        var reader = Assert.IsType<FixtureHearingReader>(provider.GetServices<HearingReader>()
            .Single(candidate => candidate.Adapter.Source == source));
        var asset = reader.First;
        var enrichment = EnrichmentCatalog.Hearing(producer);
        var search = EnrichmentCatalog.HearingSearch(producer);
        Assert.Equal("accepted", (await adapter.Import!(provider, new("fixture", null, null, null), default))!.Outcome);
        Assert.Equal("unchanged", await enrichment.Run(provider, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        Assert.Equal("permission-pending", await search.Run(provider, default));
        Assert.Empty(reader.Offsets);
        Assert.Equal(0, replies.Calls);

        await db.ExecuteAsync("""
            CREATE OR REPLACE VIEW knowledge.pending_parliamentary_affiliation AS
            SELECT 'fixture'::text AS request_key, 1::bigint AS revision, 'Alix'::text AS given_name,
                'Personnefictive'::text AS family_name, '2025-01-01'::date AS after_on;
            """);
        config[ParliamentaryHearingImport.SearchEnabled(kind)] = "true";
        Assert.Equal("incomplete-search", await search.Run(provider, default));
        Assert.Equal([0], reader.Offsets);
        Assert.Equal("fixture-index", await db.ExecuteScalarAsync<string>("SELECT stage FROM knowledge.parliamentary_hearing_search_progress"));
        reader.FailSecondPage = true;
        await DueAsync(db);
        Assert.Equal("incomplete-search", await search.Run(provider, default));
        Assert.Equal([0, 1], reader.Offsets);
        var otherResult = await SourceCatalog.Hearings(other).Collect!(provider, config, DateTimeOffset.UtcNow, default);
        Assert.Equal("accepted", otherResult.Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.hearing_collection_window
            WHERE complete AND ((source = @source AND NOT automatic) OR (source = @other AND automatic))
            """, new { source, other = other.Source }));
        reader.FailSecondPage = false;
        await DueAsync(db);
        Assert.Equal("incomplete-search", await search.Run(provider, default));
        Assert.Equal([0, 1, 1], reader.Offsets);
        reader.DeclaredTotal = 2;
        await DueAsync(db);
        Assert.Equal("incomplete-search", await search.Run(provider, default));
        await DueAsync(db);
        Assert.Equal("documentary-lead", await search.Run(provider, default));
        Assert.Equal([0, 1, 1, 0, 1], reader.Offsets);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.parliamentary_hearing_search_progress"));
        Assert.Equal(0, replies.Calls);

        var grant = reader.Adapter.Authorizations + ":0:";
        config[grant + "Id"] = asset.Document.Url + "|toc1@p1,toc1@p2";
        config[grant + "Sha256"] = asset.Document.Sha256;
        config[grant + "Reference"] = "qualification";
        config[grant + "Destination"] = new string('0', 64);
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        config[grant + "PublishFields"] = HearingRelease.DatedAffiliation;
        Assert.Equal("unchanged", await enrichment.Run(provider, default));
        Assert.Equal(0, replies.Calls);
        config[grant + "Destination"] = luna.Destination;

        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        var date = new DateOnly(2025, 3, 26);
        ObservationEvidence Evidence(string key) => new(key, "/" + key, "official_record", date, []);
        Observation[] referenceRows = [
            new PersonObservation(Evidence("holder"), "holder", "Alix", "Personnefictive"),
            new OrganizationObservation(Evidence("org"), "org", Organization, "administrative_service", "public", null, [], []),
            new PositionObservation(Evidence("role"), "holder", "org", Role, "administrative_assignment", "observed_current", AffiliationReference: true)
        ];
        var reference = new ObservationSnapshot("reference-fixture", new("directory", "1", "Annuaire fictif", "Annuaire",
            "https://reference.example.test/directory", "Licence ouverte", DateTimeOffset.UtcNow, null, new string('a', 64)),
            referenceRows, referenceRows.Length, 0, new Dictionary<string, int>());
        var accepted = await store.AcceptAsync(reference, default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, reference.Source, accepted.Revision), default);

        reader.FailEvidence = true;
        Assert.Equal("unchanged", await DrainEnrichmentAsync(database, luna, ParliamentaryHearingImport.BatchSource(config, reader.Adapter),
            () => enrichment.Run(provider, default)));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        Assert.Equal("evidence-pending", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'document-admission'"));
        await DueAsync(db);
        reader.FailEvidence = false;
        reader.TamperEvidence = true;
        Assert.Equal("unchanged", await enrichment.Run(provider, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        Assert.Equal("evidence-pending", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'document-admission'"));
        await DueAsync(db);
        reader.TamperEvidence = false;
        Assert.Equal("accepted", await enrichment.Run(provider, default));
        Assert.Equal(3, replies.Calls);
        var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("SELECT id, revision FROM ingestion.batch WHERE source = @source", new { source });
        var published = ObservationBatchAccepted.Create(batch, source, revision);
        await projection.ProjectAsync(published, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity"));
        var (canonical, alias) = await db.QuerySingleAsync<(Guid, Guid)>("SELECT canonical_id, alias_id FROM read_model.official_affiliation_identity");
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_pieces(@canonical, @alias)", new { canonical, alias }));
        await projection.ProjectAsync(published, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity"));
        await store.WithdrawAsync(source, "document", asset.Document.Url, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity"));
        Assert.Equal("unchanged", (await adapter.Import!(provider, new("fixture", null, null, null), default))!.Outcome);
        await projection.ProjectAsync(published, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.official_affiliation_identity"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.hearing_report_capture WHERE source = @source", new { source = other.Source }));
    }, qualification: false);

    private static Task DueAsync(NpgsqlConnection db) => db.ExecuteAsync("""
        UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE lease_token IS NULL
        """);

    private sealed class FixtureHearingReader(string key) : HearingReader(Registration(key))
    {
        internal static HearingSource Registration(string key) =>
            new(key, key + "-search", "Fixture:" + key, new(ReadAnnex, RequiredAnnexPositionKind: "professional_affiliation"),
                selector => selector is "auto" or "fixture", services => services.AddSingleton<HearingReader>(new FixtureHearingReader(key)));

        public HearingAsset First { get; } = Asset(key, "first", Date, Label);
        public List<int> Offsets { get; } = [];
        public bool FailSecondPage { get; set; }
        public int DeclaredTotal { get; set; } = 3;
        public bool FailEvidence { get; set; }
        public bool TamperEvidence { get; set; }
        internal override HearingSearchCursor InitialCursor => new("fixture-index");
        internal override int PagesPerAttempt => 1;

        internal override Task<HearingCollection> CollectAsync(string selector, bool scheduled, CancellationToken token) =>
            Task.FromResult(new HearingCollection([Read(First)], Window: (First.DepositedOn!.Value, First.DepositedOn.Value),
                Automatic: scheduled));

        internal override Task<HearingAsset?> RefreshAsync(HearingEditionReference reference, CancellationToken token) =>
            Task.FromResult<HearingAsset?>(reference.Scope == First.Scope ? First : null);

        internal override Task<HearingEvidence> ReadEvidenceAsync(HearingEditionReference reference, HearingReference? hearing,
            ReportPage? page, CancellationToken token) => FailEvidence ? throw new HttpRequestException() :
                Task.FromResult(new HearingEvidence(reference.Scope != First.Scope ? null :
                    TamperEvidence ? First with { OriginalDocument = "édition modifiée"u8.ToArray() } : First));

        internal override Task<HearingSearchPage> SearchAsync(HearingSearchQuery query, HearingSearchCursor cursor,
            CancellationToken token)
        {
            Assert.Equal("fixture-index", cursor.Stage);
            Offsets.Add(cursor.Offset);
            if (cursor.Offset == 1 && FailSecondPage)
                throw new HttpRequestException();
            return Task.FromResult(cursor.Offset == 0 ? new HearingSearchPage([Read(First)], new(cursor.Stage, Offset: 1), new(DeclaredTotal, ["first"])) :
                new HearingSearchPage([Read(Asset(key, "second", Date, "Intervention fictive"))], null, new(null, ["second"])));
        }

        private static HearingRead Read(HearingAsset asset) => new(_ => Task.FromResult<HearingAsset?>(asset));

        private static HearingAsset Asset(string source, string scope, string date, string label)
        {
            var url = $"https://{source}.example.test/{scope}.html";
            var bytes = Encoding.UTF8.GetBytes($"<!doctype html><html><body><h2>Liste des personnes entendues</h2><p>{date}</p><p>{label}</p></body></html>");
            var deposit = new DateOnly(2025, 4, 5);
            var document = new ObservationDocument(scope, "fixture", "Parlement fictif " + source, "Rapport fictif", url,
                "Licence ouverte", DateTimeOffset.UtcNow, deposit, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            var proof = new HearingAnnexProof(scope, url, url, ["toc1@p1", "toc1@p2"], deposit);
            return new(document, deposit, url, ReadAnnex(proof, bytes)!, bytes);
        }

        private static HearingPassage[]? ReadAnnex(HearingAnnexProof proof, byte[] bytes)
        {
            if (proof.Url != proof.Cover || !proof.Url.EndsWith($"/{proof.Scope}.html", StringComparison.Ordinal) || !HearingAnnexProof.CompleteHtml(bytes))
                return null;
            using var document = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(bytes));
            return document.QuerySelectorAll("p").Select((p, index) => new HearingPassage($"toc1@p{index + 1}", p.TextContent)).ToArray();
        }
    }
}
