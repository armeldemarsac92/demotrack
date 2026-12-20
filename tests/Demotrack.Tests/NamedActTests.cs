using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class NamedActTests
{
    private static readonly ActIdentifier Earlier = new("autorite", "42", new DateOnly(2024, 1, 15));
    private static readonly ActIdentifier Later = new("commission", "7", new DateOnly(2024, 3, 10));

    [PostgreSqlFact]
    public Task EitherArrivalOrderPublishesTheSameProofAndWithdrawalFollowsEachEndpoint() =>
        CheckPairAsync(citingFirst: false);

    [PostgreSqlFact]
    public Task APreviousCitationCanWaitForItsActAndAnIndependentAnchorCanDisputeIt() =>
        CheckPairAsync(citingFirst: true);

    [PostgreSqlFact]
    public Task ANameAloneAnUnqualifiedPointerAndTwoPossibleHoldersCannotResolveTheCitation() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var reference = new NamedAct(Earlier, "subject", []);
            await Publish(Publication("registre", '1', reference));
            await Publish(Publication("autre", '2', new NamedAct(Later, "subject",
                [Earlier with { Authority = "autre" }])));
            var ordinary = Publication("homonyme", '3', new NamedAct(Later with { Number = "8" }, "subject", []));
            var person = Assert.IsType<PersonObservation>(Assert.Single(ordinary.Observations));
            await Publish(ordinary with
            {
                Observations = [person with { Evidence = person.Evidence with { References = [Earlier.Key] } }]
            });
            await Publish(Publication("concurrent", '4', reference));
            await Publish(Publication("rapport", '5', new NamedAct(Later with { Number = "9" }, "subject", [Earlier])));
            Assert.Empty(await Links());
            await store.WithdrawAsync("concurrent", "observation", "person", default);
            Assert.Equal(["rapport"], await Links());

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }

            Task<IEnumerable<string>> Links() => db.QueryAsync<string>("""
                SELECT i.source FROM read_model.cited_identity c JOIN knowledge.identity i ON i.id = c.alias_id
                WHERE method = 'named_document_citation'
                """);
        });

    private static Task CheckPairAsync(bool citingFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var earlier = Publication("registre", 'a', new NamedAct(Earlier, "subject", []));
            var later = Publication("rapport", 'b', new NamedAct(Later, "subject", [Earlier]), identified: true);

            await Publish(citingFirst ? later : earlier);
            Assert.Empty(await History());
            await Publish(citingFirst ? earlier : later);
            Assert.Equal(["confirmed"], await History());

            var (root, alias, reference) = await db.QuerySingleAsync<(Guid, Guid, string)>("""
                SELECT c.claimant_id, c.subject_id, c.reference_id
                FROM knowledge.identity_candidate c
                JOIN knowledge.identity a ON a.id = c.claimant_id AND a.source = 'registre'
                JOIN knowledge.identity b ON b.id = c.subject_id AND b.source = 'rapport'
                WHERE c.method = 'named_document_citation' AND c.state = 'confirmed'
                """);
            Assert.Equal(Earlier.Key, reference);
            Assert.False(await projection.RebuildLegalUnitAsync("732829320", default));
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var proofPath = await CheckPublicProof();

            if (citingFirst)
            {
                await Publish(Publication("annuaire", 'c', null, identified: true));
                Assert.Equal(["confirmed", "ambiguous"], await History());
                Assert.Equal(0, await Visible());
                await store.WithdrawAsync("annuaire", "observation", "person", default);
                Assert.Equal(["confirmed", "ambiguous", "confirmed"], await History());
                Assert.Equal(proofPath, await CheckPublicProof());
            }

            var withdrawn = citingFirst ? earlier : later;
            Assert.True(await projection.RebuildAsync(withdrawn.Source, default));
            Assert.Equal(proofPath, await CheckPublicProof());
            await store.WithdrawAsync(withdrawn.Source, "document", withdrawn.Document.ExternalId, default);
            Assert.Equal("superseded", (await History()).Last());
            Assert.Equal(0, await Visible());
            Assert.True(await projection.RebuildAsync(withdrawn.Source, default));
            Assert.Equal(0, await Visible());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(proofPath)).StatusCode);

            async Task Publish(ObservationSnapshot input)
            {
                var result = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, input.Source, result.Revision), default);
            }

            Task<int> Visible() => db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM read_model.cited_identity WHERE method = 'named_document_citation'");

            async Task<string[]> History() => (await db.QueryAsync<string>("""
                SELECT current_state FROM knowledge.identity_resolution_transition
                WHERE method = 'named_document_citation' ORDER BY id
                """)).ToArray();

            async Task<string> CheckPublicProof()
            {
                var canonical = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{alias}/identity");
                Assert.Equal(root, canonical.GetProperty("canonicalId").GetGuid());
                var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{root}/verified-identity");
                string? path = null;
                foreach (var profile in new[] { canonical, legacy })
                {
                    Assert.Equal(["rapport", "registre"],
                        profile.GetProperty("identities").EnumerateArray().Select(i => i.GetProperty("source").GetString()).Order());
                    var link = Assert.Single(profile.GetProperty("links").EnumerateArray());
                    Assert.Equal("named_document_citation", link.GetProperty("method").GetString());
                    Assert.Equal(reference, link.GetProperty("referenceId").GetString());
                    var pieces = link.GetProperty("sources").EnumerateArray().ToArray();
                    Assert.Equal(2, pieces.Length);
                    var piece = Assert.Single(pieces, p => p.GetProperty("dataset").GetString() == (citingFirst ? "registre" : "rapport"));
                    Assert.Equal("page 1", piece.GetProperty("locator").GetString());
                    path = "/api/canonical/sources/" + piece.GetProperty("id").GetString();
                    var document = await client.GetFromJsonAsync<JsonElement>(path);
                    Assert.Equal(piece.GetProperty("sha256").GetString(), document.GetProperty("sha256").GetString());
                    Assert.Equal(piece.GetProperty("url").GetString(), document.GetProperty("url").GetString());
                }
                return path!;
            }
        });

    private static ObservationSnapshot Publication(string source, char digest, NamedAct? act, bool identified = false)
    {
        var day = act?.Act.IssuedOn ?? Later.IssuedOn;
        var document = new ObservationDocument(source, "1", source, "Acte de qualification",
            $"https://example.test/{source}", "Test", DateTimeOffset.UtcNow, day, new string(digest, 64));
        var evidence = new ObservationEvidence("person", "page 1", "official_record", day,
            act?.Citations.Select(r => r.Key).ToArray() ?? [], SourceRecordId: "88");
        var person = new PersonObservation(evidence, identified ? "annuaire:person:88" : source + "-titulaire",
            "Camille", "Exemple", IdentifierAuthority: identified ? "annuaire" : null, NamedAct: act);
        return new(source, document, [person], 1, 0, new Dictionary<string, int>());
    }
}
