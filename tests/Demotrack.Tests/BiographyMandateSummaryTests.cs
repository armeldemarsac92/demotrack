using System.Net;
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
