using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class BiographyMandateSummaryTests
{
    [PostgreSqlFact]
    public Task AdmittedSummaryHasUniqueIndependentMandateProofsAndLosesThemOnWithdrawal() => WithDatabase(async (database, db) =>
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var edition = new DateOnly(2026, 12, 1);
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        const string register = "senat";
        const string actor = "senat:person:12345X";
        const string chamber = "senat:org:senat";
        ObservationEvidence Proof(string key) => new(key, "Repère " + key, "official_record", edition, []);
        ObservationSnapshot Register(string version, bool homonym = false, bool omitMiddle = false) => new(register,
            new("export_sens.zip", version, "Registre parlementaire fictif", "Export fictif", "https://example.test/registre", "Licence ouverte", now, edition,
                new string(omitMiddle ? 'f' : homonym ? 'c' : 'b', 64), now.AddMinutes(omitMiddle ? 2 : homonym ? 1 : 0)),
            [.. Enumerable.Range(1, 10).Select(i => $"senat:person:{i:D5}Z")
                 .Select(key => new PersonObservation(Proof(key), key, "Ancien", "Membre")),
             new PersonObservation(Proof(actor), actor, "Camille", "Exemple"),
             new OrganizationObservation(Proof(chamber), chamber, "Chambre fictive", "parliamentary_chamber", "public", "Chamber", [], [], RegistryAuthority: true),
             Term("term-1", actor, "2000-09-10", "2006-09-10"), Term("term-2", actor, "2009-09-10", "2012-09-10"),
             .. (omitMiddle ? [] : new[] { Term("term-middle", actor, "2007-09-10", "2008-09-10") }),
             .. (homonym ? new Observation[] { new PersonObservation(Proof("homonym"), "homonym", "Camille", "Exemple"),
                 Term("other-term", "homonym", "2000-09-05", "2012-09-08") } : [])], 4, 0, new Dictionary<string, int>());
        PositionObservation Term(string key, string holder, string from, string to) => new(Proof(key), holder, chamber,
            "Mandat", "parliamentary_mandate", "ended", DateOnly.Parse(from), DateOnly.Parse(to), EffectiveFromPrecision: "day", EffectiveToPrecision: "day");
        var notice = new BiographyProfile("notice-fiction", "Camille", "Exemple",
            new("notice-fiction", "Institution biographique fictive", "Notices", "notice-fiction", "https://example.test/notice", "Notice fictive",
                now.ToString("O"), "2026-11-01", "notice", "Licence ouverte", new string('a', 64)), null,
            [new BiographyPosition("summary", "chamber", "Chambre fictive", "Institution parlementaire", "Période résumée", "public", "2000", "2012", "Paragraphe 1")
                { Kind = "parliamentary_mandate_summary" }]);
        var accepted = await BiographyManifest.AcceptAsync(database, new([notice], 1), now, default);
        Assert.Equal("accepted", accepted.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, BiographyConnector.Source, accepted.Revision), default);
        await PublishRegister(Register("first"));
        var pair = await db.QuerySingleAsync<(Guid Canonical, Guid Alias)>("SELECT canonical_id, alias_id FROM read_model.mandate_summary_identity");
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link WHERE alias_id = @Alias", new { pair.Alias }));
        Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT cardinality(members) FROM read_model.graph_incidence(@Canonical, 'person', 0)", new { pair.Canonical }));
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.mandate_summary_pieces(@Canonical, @Alias) piece
            JOIN ingestion.position_observation p USING (observation_id) WHERE p.position_kind = 'parliamentary_mandate'
            """, new { pair.Canonical, pair.Alias }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.biography_senate_check"));
        await using var api = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        using var identity = JsonDocument.Parse(await http.GetStringAsync($"/api/canonical/entities/{pair.Alias}/identity"));
        Assert.Equal(pair.Canonical, identity.RootElement.GetProperty("canonicalId").GetGuid());
        var link = Assert.Single(identity.RootElement.GetProperty("links").EnumerateArray());
        Assert.Equal(6, link.GetProperty("documentaryProofs").GetArrayLength());
        using var profiles = new SenatePages();
        var connector = new BiographyConnector(profiles, TimeProvider.System, NullLogger<BiographyConnector>.Instance);
        await BiographySenateProfiles.CollectAsync(database, connector, now, default);
        Assert.Equal(SenatePages.PrivateProfession, await db.ExecuteScalarAsync<string>("SELECT profession FROM ingestion.current_biography_senate_check"));
        Assert.DoesNotContain(SenatePages.PrivateProfession, await http.GetStringAsync($"/api/canonical/entities/{pair.Alias}/identity"));
        Assert.DoesNotContain(SenatePages.ProfileUrl, await http.GetStringAsync("/api/sources"));
        await store.WithdrawAsync(BiographyConnector.Source, "document", SenatePages.ProfileUrl, default);
        Assert.Equal("withdrawn", await db.ExecuteScalarAsync<string>("SELECT status FROM ingestion.current_biography_senate_check"));
        Assert.Null(await db.ExecuteScalarAsync<string?>("SELECT profession FROM ingestion.current_biography_senate_check"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        Assert.True(await projection.RebuildAsync(BiographyConnector.Source, default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        await PublishNotice(notice with
        {
            Document = notice.Document with { Sha256 = new string('d', 64) },
            Positions = [notice.Positions[0] with { StartsAt = "2001" }]
        }, 1);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        await PublishNotice(notice with { Document = notice.Document with { Sha256 = new string('e', 64) } }, 2);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        await PublishRegister(Register("homonym", homonym: true));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'ambiguous'"));
        await store.WithdrawAsync(register, "observation", "homonym", default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        await store.WithdrawAsync(register, "observation", "term-middle", default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link WHERE alias_id = @Alias", new { pair.Alias }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'confirmed'"));
        await PublishRegister(Register("omitted-withdrawn-term", omitMiddle: true));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
        Assert.True(await projection.RebuildAsync(register, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));

        async Task PublishNotice(BiographyProfile profile, int minute)
        {
            var result = await BiographyManifest.AcceptAsync(database, new([profile], 1), now.AddMinutes(minute), default);
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, BiographyConnector.Source, result.Revision), default);
        }

        async Task PublishRegister(ObservationSnapshot snapshot)
        {
            var result = await store.AcceptAsync(snapshot, default);
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, register, result.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task MultipleMandateSummariesRetainIndependentRegisterProofs() => CheckMultipleProofsAsync(noticeFirst: false);

    [PostgreSqlFact]
    public Task ReversingMandateDeliveryPreservesTheSameProofs() => CheckMultipleProofsAsync(noticeFirst: true);

    private static Task CheckMultipleProofsAsync(bool noticeFirst) => WithDatabase(async (database, db) =>
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var edition = new DateOnly(2026, 12, 1);
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        const string register = "registre";
        const string other = "archives";
        const string actor = "registre:person:88";
        const string chamber = "chamber";
        const string yearly = "biographies:position:notice-fiction:year";
        const string monthly = "biographies:position:notice-fiction:month";
        ObservationEvidence Proof(string key) => new(key, "Repère " + key, "official_record", edition, []);
        PositionObservation Term(string key, string holder, string from, string to) => new(Proof(key) with { SourceRecordId = "record:" + key }, holder, chamber,
            "Mandat", "parliamentary_mandate", "ended", DateOnly.Parse(from), DateOnly.Parse(to), EffectiveFromPrecision: "day", EffectiveToPrecision: "day");
        ObservationSnapshot Register(string source, char digest, bool homonym = false) => new(source,
            new(source, digest.ToString(), source, "Registre parlementaire fictif", "https://example.test/" + source, "Licence ouverte", now, edition,
                new string(digest, 64), now.AddMinutes(homonym ? 1 : 0)),
            [new PersonObservation(Proof(actor) with { SourceRecordId = "88" }, actor, "Camille", "Exemple", IdentifierAuthority: register),
             new OrganizationObservation(Proof(chamber), chamber, "Chambre fictive", "parliamentary_chamber", "public", "Chamber", [], [], RegistryAuthority: true),
             Term("term-1", actor, "2000-09-10", "2006-09-10"), Term("term-2", actor, "2009-09-10", "2012-09-10"),
             .. (homonym ? new Observation[] { new PersonObservation(Proof("homonym"), "homonym", "Camille", "Exemple"),
                 Term("other-term", "homonym", "2000-09-05", "2012-09-08") } : [])], 4, 0, new Dictionary<string, int>());
        var year = new BiographyPosition("year", "chamber", "Chambre fictive", "Institution parlementaire", "Période résumée", "public", "2000", "2012", "Paragraphe 1")
        { Kind = "parliamentary_mandate_summary" };
        var notice = new BiographyProfile("notice-fiction", "Camille", "Exemple",
            new("notice-fiction", "Institution biographique fictive", "Notices", "notice-fiction", "https://example.test/notice", "Notice fictive",
                now.ToString("O"), "2026-11-01", "notice", "Licence ouverte", new string('a', 64)), null,
            [year, year with { Id = "month", StartsAt = "2000-09", EndsAt = "2012-09", Locator = "Paragraphe 2" }]);
        long noticeRevision = 0;
        var knownReferences = new HashSet<string>();
        var registerSources = new HashSet<string> { register };
        if (noticeFirst)
        {
            await PublishNotice();
            await Publish(Register(register, 'b'));
        }
        else
        {
            await Publish(Register(register, 'b'));
            await PublishNotice();
        }
        var canonical = await db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = @register AND kind = 'person'", new { register });
        var alias = await db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = @source AND kind = 'person'", new { source = BiographyConnector.Source });
        await using var api = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        await CheckProofs(2, yearly, monthly);

        await Publish(Register(register, 'c', homonym: true));
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'ambiguous'"));
        await CheckUnlinked();
        await store.WithdrawAsync(register, "observation", noticeFirst ? "record:other-term" : "homonym", default);
        await CheckProofs(2, yearly, monthly);
        await Publish(Register(other, 'd'));
        registerSources.Add(other);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.identified_person_link WHERE canonical_id = @canonical", new { canonical }));
        var references = await CheckProofs(4, yearly, monthly);
        await Rebuild();
        Assert.Equal(references, await CheckProofs(4, yearly, monthly));

        var removed = noticeFirst ? monthly : yearly;
        var remaining = noticeFirst ? yearly : monthly;
        await store.WithdrawAsync(BiographyConnector.Source, "observation", removed, default);
        var surviving = await CheckProofs(2, remaining);
        var removedReference = Assert.Single(references.Except(surviving));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + removedReference)).StatusCode);
        await Rebuild();
        Assert.Equal(surviving, await CheckProofs(2, remaining));

        // The surviving notice remains corroborated by the independently
        // identified register even if the preferred document disappears.
        var removedRegister = noticeFirst ? register : other;
        await store.WithdrawAsync(removedRegister, "document", removedRegister, default);
        registerSources.Remove(removedRegister);
        canonical = await db.QuerySingleAsync<Guid>("SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @actor",
            new { source = registerSources.Single(), actor });
        var retained = await CheckProofs(1, remaining);
        Assert.Equal(2, surviving.Except(retained).Count());
        await Rebuild();
        Assert.Equal(retained, await CheckProofs(1, remaining));

        await store.WithdrawAsync(BiographyConnector.Source, "observation", remaining, default);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + surviving.Single(path =>
            path.StartsWith($"pg1:position:{BiographyConnector.Source}:", StringComparison.Ordinal)))).StatusCode);
        await CheckUnlinked();
        await Rebuild();
        await CheckUnlinked();

        async Task PublishNotice()
        {
            var result = await BiographyManifest.AcceptAsync(database, new([notice], 1), now, default);
            Assert.Equal("accepted", result.Outcome);
            noticeRevision = result.Revision;
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, BiographyConnector.Source, result.Revision), default);
        }

        async Task Publish(ObservationSnapshot input)
        {
            var result = await store.AcceptAsync(input, default);
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
        }

        async Task Rebuild()
        {
            foreach (var source in noticeFirst ? new[] { other, register, BiographyConnector.Source } : new[] { BiographyConnector.Source, register, other })
                Assert.True(await projection.RebuildAsync(source, default));
        }

        async Task<string[]> CheckProofs(int count, params string[] summaries)
        {
            Assert.Equal(count, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'confirmed'
                  AND (claimant_id, subject_id) = (@canonical, @alias)
                """, new { canonical, alias }));
            Assert.Equal(count, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity_support"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.current_person_link WHERE alias_id = @alias", new { alias }));
            Assert.Equal(registerSources.Count + 1, await db.ExecuteScalarAsync<int>("SELECT cardinality(members) FROM read_model.graph_incidence(@canonical, 'person', 0)", new { canonical }));
            var current = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{alias}/identity");
            Assert.Equal(canonical, current.GetProperty("canonicalId").GetGuid());
            var legacy = await http.GetFromJsonAsync<JsonElement>($"/api/persons/{alias}/verified-identity");
            string[] References(JsonElement profile)
            {
                var links = profile.GetProperty("links").EnumerateArray().Where(link => link.GetProperty("method").GetString() == "mandate_summary").ToArray();
                Assert.Equal(count / summaries.Length, links.Length);
                foreach (var link in links)
                {
                    var pieces = link.GetProperty("documentaryProofs").EnumerateArray().ToArray();
                    Assert.Equal(4 + summaries.Length, pieces.Length);
                    Assert.Equal(pieces.Length, pieces.Select(piece => piece.GetProperty("observationId").GetInt64()).Distinct().Count());
                }
                return links.SelectMany(link => link.GetProperty("sources").EnumerateArray())
                    .Select(piece => piece.GetProperty("id").GetString()!)
                    .Where(id => id.StartsWith("pg1:position:", StringComparison.Ordinal)).Distinct().Order().ToArray();
            }
            // Both APIs must retain exactly the same published references for the summary pieces.
            var paths = References(current);
            Assert.Equal(summaries.Select(summary => CanonicalReads.Reference("position", BiographyConnector.Source, noticeRevision, summary)).Order(),
                paths.Where(path => path.StartsWith($"pg1:position:{BiographyConnector.Source}:", StringComparison.Ordinal)));
            foreach (var source in new[] { register, other })
                Assert.Equal(registerSources.Contains(source) ? 2 : 0,
                    paths.Count(path => path.StartsWith($"pg1:position:{source}:", StringComparison.Ordinal)));
            Assert.Equal(paths, References(legacy));
            foreach (var path in paths.Where(knownReferences.Add))
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + path)).StatusCode);
            return paths;
        }

        async Task CheckUnlinked()
        {
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_summary_identity"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = 'confirmed'"));
            var profile = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{alias}/identity");
            Assert.Equal(alias, profile.GetProperty("canonicalId").GetGuid());
            Assert.Empty(profile.GetProperty("links").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/persons/{alias}/verified-identity")).StatusCode);
        }
    });

    [PostgreSqlFact]
    public Task RebuildingOneSpellingKeepsAllCompetingIdentities() => CheckAnchoredProofsAsync(summaryAnchor: false);

    [PostgreSqlFact]
    public Task LinkedSummariesKeepTheirRepresentativeAndBothProofs() => CheckAnchoredProofsAsync(summaryAnchor: true);

    private static Task CheckAnchoredProofsAsync(bool summaryAnchor) => WithDatabase(async (database, db) =>
    {
        var store = new SnapshotStore(database);
        var projection = new IdentityProjection(database);
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var edition = new DateOnly(2026, 12, 1);
        await Publish("register", 'a', false, "Camille");
        if (!summaryAnchor)
            await Publish("register-copy", 'b', false, "Camille Anne");
        await Publish("summary", 'c', true, "Camille");
        await Publish("summary-copy", 'd', true, summaryAnchor ? "Camille" : "Camille Anne");
        await CheckProofs();
        Assert.True(await projection.RebuildAsync("register", default));
        await CheckProofs();
        Assert.True(await projection.RebuildAsync("summary-copy", default));
        await CheckProofs();

        async Task Publish(string source, char digest, bool summary, string givenName)
        {
            var authority = summary == summaryAnchor ? (summary ? "summary" : "register") : null;
            var actor = (authority ?? source) + ":person:88";
            ObservationEvidence Proof(string key) => new(key, "Repère " + key, "official_record", edition, []);
            var result = await store.AcceptAsync(new(source,
                new(source, "v1", source, "Parcours fictif", "https://example.test/" + source, "Licence ouverte", now, edition,
                    new string(digest, 64), now),
                [new PersonObservation(Proof(actor) with { SourceRecordId = "88" }, actor, givenName, "Exemple", IdentifierAuthority: authority),
                 new OrganizationObservation(Proof("chamber"), "chamber", "Chambre fictive",
                     summary ? "documented_organization" : "parliamentary_chamber", "public", "Chamber", [], [], RegistryAuthority: !summary),
                 new PositionObservation(Proof("term"), actor, "chamber", "Mandat",
                     summary ? "parliamentary_mandate_summary" : "parliamentary_mandate", "ended",
                     new DateOnly(2001, 1, 1), new DateOnly(2012, 1, 1), EffectiveFromPrecision: "day", EffectiveToPrecision: "day")],
                3, 0, new Dictionary<string, int>()), default);
            Assert.Equal("accepted", result.Outcome);
            if (summary)
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.observation_document (observation_id, document_id)
                    SELECT o.id, b.document_id FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
                    WHERE b.id = @BatchId
                    """, new { result.BatchId });
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
        }

        async Task CheckProofs()
        {
            var expected = summaryAnchor ? "confirmed" : "ambiguous";
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'mandate_summary' AND state = @expected
                """, new { expected }));
            Assert.Equal(summaryAnchor ? 2 : 0, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.mandate_summary_identity_support link
                JOIN knowledge.identity root ON root.id = link.canonical_id
                JOIN knowledge.identity peer ON peer.id = link.alias_id
                JOIN ingestion.observation piece ON piece.id = link.canonical_observation_id
                JOIN ingestion.batch b ON b.id = piece.batch_id
                WHERE root.source = 'summary' AND peer.source = 'register' AND b.source IN ('summary', 'summary-copy')
                """));
        }
    });

    private sealed class SenatePages : HttpMessageHandler, IHttpClientFactory
    {
        internal const string ProfileUrl = "https://www.senat.fr/senateur/exemple12345x.html";
        internal const string PrivateProfession = "Profession interne fictive";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var links = string.Concat(Enumerable.Range(0, 100).Select(i => $"<a href=\"/senateur/fixture{i:D5}a.html\">Fiche</a>"));
            var html = request.RequestUri == BiographyConnector.SenateIndex
                ? $"<main>{links}<a href=\"/senateur/exemple12345x.html\">Fiche</a></main>"
                : request.RequestUri?.AbsoluteUri == ProfileUrl
                    ? $"<main><h1>Camille Exemple</h1><dl><dt>Profession :</dt><dd>{PrivateProfession}</dd></dl></main>"
                    : throw new InvalidOperationException("Requête inattendue vers le transport fictif.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html")
            });
        }
    }
}
