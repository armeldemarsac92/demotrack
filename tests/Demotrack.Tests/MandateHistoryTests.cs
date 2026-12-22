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

public sealed partial class TerritorialMandateProjectionTests
{
    private const string RegionalCsvHeader = "Code de la région;Libellé de la région;Code de la section départementale;Nom de l'élu;Prénom de l'élu;Date de début du mandat;Libellé de la fonction;Date de début de la fonction\n";
    private const string FormerCouncillor = "11;Île-de-France;75;Exemple;Lou;2021-07-02;;\n";
    private const string NewCouncillor = "11;Île-de-France;75;Exemple;Alix;2028-07-02;;\n";

    [PostgreSqlFact]
    public Task RenewedCouncilsKeepIndependentHistoricalMandatesUntilWithdrawal() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2028, 6, 30, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var rne = await ReadRegisterAsync(clock, FormerCouncillor);
        var idf = await ReadDirectoryAsync(clock, """
            [{"id":1,"mandature":"2021-2028","prenom":"Lou","nom":"Exemple","date_debut_mandat":"2021-07-02"}]
            """);
        await PublishCouncilEditionAsync(store, projection, rne);
        await PublishCouncilEditionAsync(store, projection, idf);
        var former = await db.QuerySingleAsync<(Guid Canonical, Guid Alias)>("""
            SELECT canonical_id, alias_id FROM read_model.territorial_mandate_identity
            """);

        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var entity = $"/api/canonical/entities/{former.Canonical}";
        var originalPositions = await ItemsAsync(http, $"{entity}/positions");
        Assert.Equal(2, originalPositions.Length);
        var proofs = originalPositions.ToDictionary(row => row.GetProperty("source").GetString()!, ProofPath);
        var historicalLinks = await IdentityLinksAsync();

        clock.Now = clock.Now.AddDays(3);
        await PublishCouncilEditionAsync(store, projection, await ReadRegisterAsync(clock, NewCouncillor));
        await PublishCouncilEditionAsync(store, projection, await ReadDirectoryAsync(clock, """
            [{"id":1,"mandature":"2028-2034","prenom":"Alix","nom":"Exemple","date_debut_mandat":"2028-07-02"}]
            """));

        await AssertHistoricalMandatesAsync();
        foreach (var reference in historicalLinks)
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/canonical/sources/{reference}")).StatusCode);
        await projection.RebuildAsync(rne.Source, default);
        await projection.RebuildAsync(idf.Source, default);
        await AssertHistoricalMandatesAsync();

        await store.WithdrawAsync(rne.Source, "document", rne.Document.PublicKey!, default);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proofs[rne.Source])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(proofs[idf.Source])).StatusCode);
        Assert.Equal(former.Alias, await db.ExecuteScalarAsync<Guid>("""
            SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)
            """, new { former.Alias }));
        Assert.Equal(proofs[idf.Source], ProofPath(Assert.Single(await ItemsAsync(http,
            $"/api/canonical/entities/{former.Alias}/positions"))));
        Assert.Single(await ItemsAsync(http, $"/api/canonical/graph/{former.Alias}/neighbors"));

        var idfPerson = idf.Observations.OfType<PersonObservation>().Single();
        await store.WithdrawAsync(idf.Source, "observation", idfPerson.Evidence.ExternalId, default);
        await projection.RebuildAsync(rne.Source, default);
        await projection.RebuildAsync(idf.Source, default);
        foreach (var proof in proofs.Values)
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
        foreach (var reference in historicalLinks)
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/sources/{reference}")).StatusCode);
        foreach (var person in new[] { former.Canonical, former.Alias })
        {
            Assert.Empty(await ItemsAsync(http, $"/api/canonical/entities/{person}/positions"));
            Assert.Empty(await db.QueryAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@person)", new { person }));
        }
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position
            WHERE source = @Source AND temporal_status = 'observed_current' AND effective_from = DATE '2028-07-02'
            """, new { rne.Source }));

        async Task AssertHistoricalMandatesAsync()
        {
            Assert.Equal(historicalLinks, await IdentityLinksAsync());
            var identity = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{former.Alias}/identity");
            Assert.Equal(former.Canonical, identity.GetProperty("canonicalId").GetGuid());
            var link = Assert.Single(identity.GetProperty("links").EnumerateArray());
            Assert.Equal(2, link.GetProperty("documentaryProofs").GetArrayLength());

            var observations = await ItemsAsync(http, $"{entity}/positions");
            Assert.Equal(proofs.Values.Order(), observations.Select(ProofPath).Order());
            var episode = Assert.Single(await ItemsAsync(http, $"{entity}/chronology"));
            var corroboration = Assert.Single(episode.GetProperty("factEvidence").EnumerateArray());
            Assert.Equal(proofs.Values.Order(), new[] { ProofPath(episode), ProofPath(corroboration) }.Order());
            Assert.All(observations.Append(episode), position =>
            {
                Assert.NotEqual("observed_current", position.GetProperty("temporalStatus").GetString());
                Assert.Equal("2021-07-02", position.GetProperty("effectiveFrom").GetString());
                Assert.Equal(JsonValueKind.Null, position.GetProperty("effectiveTo").ValueKind);
            });
            var legacy = await http.GetFromJsonAsync<JsonElement>($"/api/persons/canonical:person:{former.Canonical}");
            Assert.Equal(former.Canonical, legacy.GetProperty("canonicalId").GetGuid());
            var mandateEpisode = Assert.Single(legacy.GetProperty("positions").EnumerateArray());
            Assert.Equal(proofs.Values.Order(), mandateEpisode.GetProperty("sources").EnumerateArray().Select(ProofPath).Order());
            Assert.NotEqual("observed", mandateEpisode.GetProperty("status").GetString());
            Assert.Equal("2021-07-02", mandateEpisode.GetProperty("startDate").GetString());
            Assert.Equal(JsonValueKind.Null, mandateEpisode.GetProperty("endDate").ValueKind);

            foreach (var edition in new[] { rne, idf })
            {
                var mandate = edition.Observations.OfType<PositionObservation>().Single();
                var proof = await http.GetFromJsonAsync<JsonElement>(proofs[edition.Source]);
                Assert.Equal(edition.Document.Sha256, proof.GetProperty("sha256").GetString());
                Assert.Equal(mandate.Evidence.Locator, proof.GetProperty("locator").GetString());
                Assert.Equal("2028-06-30", proof.GetProperty("observedAt").GetString());
            }

            var office = Assert.Single(await ItemsAsync(http, $"/api/canonical/graph/{former.Canonical}/neighbors"));
            Assert.Equal("HOLDS_OFFICE_AT", office.GetProperty("relationshipType").GetString());
            var edgeId = office.GetProperty("edgeId").GetInt64();
            var evidence = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/edges/{edgeId}/evidence?rootId={former.Canonical}");
            var support = Assert.Single(evidence.GetProperty("corroboratingProofs").EnumerateArray());
            var graphProofs = new[] { evidence.GetProperty("proof"), support.GetProperty("proof") };
            foreach (var edition in new[] { rne, idf })
            {
                var proof = Assert.Single(graphProofs, item => item.GetProperty("source").GetString() == edition.Source);
                Assert.Equal(1, proof.GetProperty("revision").GetInt64());
                var edge = proof.GetProperty("source").GetString() == graphProofs[0].GetProperty("source").GetString()
                    ? edgeId : support.GetProperty("edgeId").GetInt64();
                var reference = CanonicalReads.Reference($"edge-{edge}", edition.Source, 1, proof.GetProperty("observationKey").GetString()!);
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/canonical/sources/{reference}")).StatusCode);
                Assert.Equal(edition.Document.Sha256, proof.GetProperty("documentSha256").GetString());
                Assert.Equal(edition.Observations.OfType<PositionObservation>().Single().Evidence.Locator,
                    proof.GetProperty("locator").GetString());
                Assert.Equal(JsonValueKind.Null, proof.GetProperty("effectiveTo").ValueKind);
            }
        }

        async Task<string[]> IdentityLinksAsync()
        {
            var identity = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{former.Alias}/identity");
            var link = Assert.Single(identity.GetProperty("links").EnumerateArray());
            return link.GetProperty("sources").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).Order().ToArray();
        }
    });

    [PostgreSqlFact]
    public Task HistoricalMandatesSurviveOnlyCompleteEditionsAndNeverResurrectCorrectedProofs() => WithDatabase(async (data, db) =>
    {
        const string publisher = "synthetic-regional-publisher";
        const string another = "11;Île-de-France;77;Exemple;Camille;2028-07-02;;\n";
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);

        var edition = await EditionAsync(FormerCouncillor + NewCouncillor, 'a', new DateOnly(2028, 6, 28));
        await PublishCouncilEditionAsync(store, projection, edition);
        var fact = edition.Observations.OfType<PositionObservation>().Single(position => position.TemporalStatus == "ended");
        var former = await db.QuerySingleAsync<Guid>("""
            SELECT person_id FROM read_model.position WHERE external_id = @key
            """, new { key = fact.Evidence.ExternalId });
        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var entity = $"/api/canonical/entities/{former}";
        async Task<JsonElement> PositionAsync() => Assert.Single(await ItemsAsync(http, $"{entity}/positions"));
        var initialProof = ProofPath(await PositionAsync());

        clock.Now = clock.Now.AddDays(1);
        var incomplete = await EditionAsync(NewCouncillor, 'b');
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(incomplete, default));
        Assert.Equal(initialProof, ProofPath(await PositionAsync()));

        clock.Now = clock.Now.AddDays(1);
        var corrected = await EditionAsync(FormerCouncillor + NewCouncillor, 'c', new DateOnly(2028, 6, 30));
        var correctedFact = corrected.Observations.OfType<PositionObservation>().Single(position => position.TemporalStatus == "ended");
        Assert.Equal(fact.Evidence.ExternalId, correctedFact.Evidence.ExternalId);
        Assert.Equal(fact.PersonKey, correctedFact.PersonKey);
        Assert.Equal(fact.OrganizationKey, correctedFact.OrganizationKey);
        Assert.Equal(fact.EffectiveFrom, correctedFact.EffectiveFrom);
        Assert.Equal(fact.Mandate!.Role, correctedFact.Mandate!.Role);
        await PublishCouncilEditionAsync(store, projection, corrected);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(initialProof)).StatusCode);
        var correctedProof = ProofPath(await PositionAsync());
        Assert.NotEqual(initialProof, correctedProof);

        clock.Now = clock.Now.AddDays(1);
        await PublishCouncilEditionAsync(store, projection, await EditionAsync(NewCouncillor + another, 'd'));
        await projection.RebuildAsync(publisher, default);
        var past = await PositionAsync();
        Assert.Equal(correctedProof, ProofPath(past));
        Assert.Equal("ended", past.GetProperty("temporalStatus").GetString());
        Assert.Equal("2028-06-30", past.GetProperty("effectiveTo").GetString());
        var proof = await http.GetFromJsonAsync<JsonElement>(correctedProof);
        Assert.Equal(corrected.Document.Sha256, proof.GetProperty("sha256").GetString());
        Assert.Equal(correctedFact.Evidence.Locator, proof.GetProperty("locator").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(initialProof)).StatusCode);

        await store.WithdrawAsync(publisher, "document", corrected.Document.PublicKey!, default);
        await projection.RebuildAsync(publisher, default);
        Assert.Empty(await ItemsAsync(http, $"{entity}/positions"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{entity}/chronology")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(initialProof)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(correctedProof)).StatusCode);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

        async Task<ObservationSnapshot> EditionAsync(string rows, char digest, DateOnly? formerEnd = null)
        {
            var snapshot = await ReadRegisterAsync(clock, rows);
            return snapshot with
            {
                Source = publisher,
                Document = snapshot.Document with
                {
                    ExternalId = "council-editions",
                    Producer = "Collectivité fictive",
                    Url = "https://council.example.org/editions",
                    Sha256 = new string(digest, 64),
                    PublicKey = $"{publisher}:{new string(digest, 64)}"
                },
                Observations = snapshot.Observations.Select(observation =>
                    observation is PositionObservation position && position.EffectiveFrom == new DateOnly(2021, 7, 2)
                    ? position with { TemporalStatus = "ended", EffectiveTo = formerEnd, EffectiveToPrecision = "day" }
                    : observation).ToArray()
            };
        }
    });

    [PostgreSqlFact]
    public Task ANewRegisterCanConfirmAPersonFromARetainedCouncil() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var first = await ReadRegisterAsync(clock, FormerCouncillor);
        var birth = PersonBirthDate.ParseIso("1974-04-03", "registre/etat-civil");
        first = first with
        {
            Observations = first.Observations.Select(item => item is PersonObservation person
                ? person with { BirthDate = birth, BirthOrigin = new("rne", person.Evidence.ExternalId, true) }
                : item).ToArray()
        };
        await PublishCouncilEditionAsync(store, projection, first);
        clock.Now = clock.Now.AddDays(1);
        await PublishCouncilEditionAsync(store, projection, await ReadRegisterAsync(clock, NewCouncillor));

        var document = new ObservationDocument("annuaire", "1", "Autre registre", "Annuaire",
            "https://example.test/annuaire", "Test", clock.Now, new DateOnly(2028, 7, 4), new string('b', 64));
        var record = new PersonObservation(new("personne", "fiche", "official_record", null, []),
            "annuaire:person:1", "Lou", "Exemple", OfficialId: new("annuaire", "1", true), BirthDate: birth)
        { BirthOrigin = new("annuaire", "1", true) };
        await PublishCouncilEditionAsync(store, projection, new("annuaire", document, [record], 1, 0, new Dictionary<string, int>()));
        var root = await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.person_record_evidence");
        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var identity = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{root}/identity");
        var link = Assert.Single(identity.GetProperty("links").EnumerateArray());
        var proof = Assert.Single(link.GetProperty("sources").EnumerateArray(), s => s.GetProperty("dataset").GetString() == first.Source);
        Assert.Equal(first.Document.Sha256, proof.GetProperty("sha256").GetString());
        await store.WithdrawAsync(first.Source, "document", first.Document.PublicKey!, default);
        Assert.Empty(await db.QueryAsync<Guid>("SELECT canonical_id FROM read_model.person_record_evidence"));
    });

    [PostgreSqlFact]
    public Task RestoredPeopleUseTheOriginalBirthEvidenceAndDocumentRevision() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var first = await ReadRegisterAsync(clock, FormerCouncillor +
            "11;Île-de-France;77;Exemple;Lou;2021-07-02;;\n11;Île-de-France;78;Exemple;Lou;2021-07-02;;\n");
        var years = new Queue<string?>(["1970", "1971", null]);
        first = first with
        {
            Observations = first.Observations.Select(item => item is PersonObservation person
                ? person with { BirthDate = PersonBirthDate.ParseIso(years.Dequeue(), person.Evidence.Locator) }
                : item).ToArray()
        };
        await PublishCouncilEditionAsync(store, projection, first);
        var id = await db.QuerySingleAsync<Guid>("""
            SELECT entity_id FROM read_model.projected_identity
            JOIN ingestion.person_birth_date USING (observation_id) WHERE value = '1970-01-01'
            """);
        var audit = new IdentityCandidateAudit(data);
        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        async Task CheckAsync()
        {
            await audit.AuditAsync(default);
            var peer = Assert.Single(await ItemsAsync(http, $"/api/canonical/entities/{id}/name-matches"));
            var evidence = await http.GetFromJsonAsync<JsonElement>(ProofPath(peer));
            Assert.Equal(first.Document.Sha256, evidence.GetProperty("sha256").GetString());
        }

        await CheckAsync();
        clock.Now = clock.Now.AddDays(1);
        var second = await ReadRegisterAsync(clock, NewCouncillor +
            "11;Île-de-France;77;Exemple;Claude;2028-07-02;;\n11;Île-de-France;78;Exemple;Dominique;2028-07-02;;\n");
        await PublishCouncilEditionAsync(store, projection, second);
        await CheckAsync();
        await store.WithdrawAsync(second.Source, "document", second.Document.PublicKey!, default);
        await CheckAsync();
    });

    [PostgreSqlFact]
    public Task WithdrawingTheNewRosterDoesNotWithdrawTheFormerCouncil() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var first = await ReadRegisterAsync(clock, FormerCouncillor);
        await PublishCouncilEditionAsync(store, projection, first);
        clock.Now = clock.Now.AddDays(1);
        var second = await ReadRegisterAsync(clock, NewCouncillor);
        await PublishCouncilEditionAsync(store, projection, second);
        Assert.Equal("unchanged", (await store.AcceptAsync(second, default)).Outcome);
        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var council = await db.QuerySingleAsync<Guid>("SELECT DISTINCT organization_id FROM read_model.position");
        async Task<JsonElement[]> MembersAsync() => (await http.GetFromJsonAsync<JsonElement>($"/api/organizations/{council}"))
            .GetProperty("positions").EnumerateArray().ToArray();
        Assert.Equal(2, (await MembersAsync()).Length);
        await store.WithdrawAsync(second.Source, "document", second.Document.PublicKey!, default);
        var retained = first.Observations.OfType<PositionObservation>().Single().Evidence.ExternalId;
        const string positions = "SELECT external_id FROM read_model.position";
        Assert.Equal(retained, await db.QuerySingleAsync<string>(positions));
        await projection.RebuildAsync(first.Source, default);
        Assert.Equal(retained, await db.QuerySingleAsync<string>(positions));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation"));
        Assert.Single(await MembersAsync());
    });

    [PostgreSqlFact]
    public Task SkippedDeliveryDistinguishesARepeatedObservationFromACorrection() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var original = await ReadRegisterAsync(clock, FormerCouncillor + NewCouncillor);
        await PublishCouncilEditionAsync(store, projection, original);
        clock.Now = clock.Now.AddDays(1);
        var revised = await ReadRegisterAsync(clock, NewCouncillor + FormerCouncillor);
        revised = revised with
        {
            Observations = revised.Observations.Select(o => o is PositionObservation role &&
                role.EffectiveFrom == new DateOnly(2028, 7, 2) ? role with { Title = "Titre rectifié" } : o).ToArray()
        };
        var pending = await store.AcceptAsync(revised, default);
        clock.Now = clock.Now.AddDays(1);
        var renewal = await ReadRegisterAsync(clock, """
            11;Île-de-France;75;Exemple;Maxime;2028-07-04;;
            11;Île-de-France;77;Exemple;Camille;2028-07-04;;
            """);
        await PublishCouncilEditionAsync(store, projection, renewal);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(pending.BatchId!.Value, revised.Source, pending.Revision), default);
        await projection.RebuildAsync(renewal.Source, default);
        Assert.Equal(new[] { "2021-07-02", "2028-07-02", "2028-07-04", "2028-07-04" },
            await db.QueryAsync<string>("SELECT effective_from::text FROM read_model.position ORDER BY effective_from"));

        var correction = revised.Observations.OfType<PositionObservation>().Single(role => role.Title == "Titre rectifié");
        var person = await db.QuerySingleAsync<Guid>("""
            SELECT person_id FROM read_model.position WHERE external_id = @key
            """, new { key = correction.Evidence.ExternalId });
        await using var api = await StartApiAsync(data);
        using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        var position = Assert.Single(await ItemsAsync(http, $"/api/canonical/entities/{person}/positions"));
        Assert.Equal(correction.Title, position.GetProperty("title").GetString());
        Assert.Equal(pending.Revision, position.GetProperty("revision").GetInt64());
        Assert.Equal(revised.Document.Sha256, position.GetProperty("documentSha256").GetString());
        var initialProof = CanonicalReads.Reference("position", original.Source, 1, correction.Evidence.ExternalId);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/sources/{initialProof}")).StatusCode);
    });

    [PostgreSqlFact]
    public async Task FirstHistoricalRosterCanUseTheLastAcceptedLegacyRosterBeforeDelivery()
    {
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var first = (await ReadRegisterAsync(clock, FormerCouncillor)) with { RetainPositionHistory = false };
        clock.Now = clock.Now.AddDays(1);
        var legacy = await ReadRegisterAsync(clock, FormerCouncillor + NewCouncillor);
        var second = legacy with
        {
            RetainPositionHistory = false,
            Observations = [.. legacy.Observations.Select(o => o is PositionObservation role
                ? role with { AffiliationReference = true }
                : o with { Evidence = o.Evidence with { ObservedOn = null } })]
        };
        clock.Now = clock.Now.AddDays(1);
        var current = await ReadRegisterAsync(clock, """
            11;Île-de-France;75;Exemple;Maxime;2028-07-04;;
            11;Île-de-France;76;Exemple;Noémie;2028-07-04;;
            """);
        foreach (var delayed in new[] { false, true })
            await WithDatabase(async (data, db) =>
            {
                var store = new SnapshotStore(data);
                var projection = new IdentityProjection(data);
                await PublishCouncilEditionAsync(store, projection, first);
                var accepted = await store.AcceptAsync(second, default);
                var delivery = ObservationBatchAccepted.Create(accepted.BatchId!.Value, second.Source, accepted.Revision);
                if (!delayed)
                    await projection.ProjectAsync(delivery, default);
                await PublishCouncilEditionAsync(store, projection, current);
                await projection.ProjectAsync(delivery, default);
                await projection.RebuildAsync(current.Source, default);
                Assert.Equal(second.Observations.OfType<PositionObservation>().Select(p => p.Evidence.ExternalId).Order(),
                    await db.QueryAsync<string>("""
                        SELECT p.external_id FROM read_model.position p
                        JOIN ingestion.observation_document l USING (observation_id)
                        JOIN ingestion.document d ON d.id = l.document_id
                        WHERE d.sha256 = @Sha256 ORDER BY p.external_id
                        """, new { second.Document.Sha256 }));
            });
    }

    [PostgreSqlFact]
    public async Task ReorderedRostersRetainNewAndCorrectedEpisodesWithTheirOwnEvidence()
    {
        const string publisher = "synthetic-regional-publisher";
        var clock = new TestClock(new DateTimeOffset(2028, 7, 3, 12, 0, 0, TimeSpan.Zero));
        var first = await EditionAsync(FormerCouncillor);
        var original = first.Observations.OfType<PositionObservation>().Single();
        clock.Now = clock.Now.AddHours(12);
        var partial = (await EditionAsync(NewCouncillor)) with { Rejected = 1 };
        clock.Now = clock.Now.AddHours(12);
        var second = await EditionAsync(NewCouncillor + FormerCouncillor.Replace("2021-07-02", "2021-07-03") +
            "11;Île-de-France;77;Exemple;Camille;2028-07-02;;\n");
        var revised = second.Observations.OfType<PositionObservation>().Single(p => p.EffectiveFrom == new DateOnly(2021, 7, 3));
        second = second with
        {
            Corrections = [new(publisher, second.Document.Sha256, original.Evidence.ExternalId,
            revised.Evidence.ExternalId, second.Document.Url)]
        };
        var restricted = second.Observations.OfType<PersonObservation>().Single(p => p.GivenName == "Camille");
        var retained = second.Observations.OfType<PositionObservation>().Where(p => p.PersonKey != restricted.SourceEntityId).ToArray();
        clock.Now = clock.Now.AddDays(1);
        var third = await EditionAsync("""
            11;Île-de-France;75;Exemple;Maxime;2028-07-04;;
            11;Île-de-France;76;Exemple;Noémie;2028-07-04;;
            11;Île-de-France;77;Exemple;Solène;2028-07-04;;
            """);
        var expected = third.Observations.OfType<PositionObservation>().Concat(retained).Select(p => p.Evidence.ExternalId).Order();

        foreach (var delayed in new[] { false, true })
        {
            await WithDatabase(async (data, db) =>
            {
                var store = new SnapshotStore(data);
                var projection = new IdentityProjection(data);
                await PublishCouncilEditionAsync(store, projection, first);
                await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(partial, default));
                await store.WithdrawAsync(publisher, "observation", restricted.Evidence.ExternalId, default);
                var accepted = await store.AcceptAsync(second, default);
                Assert.Equal(2, accepted.Revision);
                var delivery = ObservationBatchAccepted.Create(accepted.BatchId!.Value, publisher, accepted.Revision);
                if (!delayed)
                    await projection.ProjectAsync(delivery, default);
                await PublishCouncilEditionAsync(store, projection, third);
                if (delayed)
                    await projection.ProjectAsync(delivery, default);
                await using var api = await StartApiAsync(data);
                using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
                await AssertHistoryAsync();
                await projection.ProjectAsync(delivery, default);
                Assert.True(await projection.RebuildAsync(publisher, default));
                await AssertHistoryAsync();
                await store.WithdrawAsync(publisher, "document", third.Document.PublicKey!, default);
                Assert.Equal(retained.Select(r => r.Evidence.ExternalId).Order(),
                    await db.QueryAsync<string>("SELECT external_id FROM read_model.position ORDER BY external_id"));
                Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation"));

                // A rectified key still carries the original withdrawal, even
                // after the revised exercise has been retained in a third file.
                await store.WithdrawAsync(publisher, "observation", original.Evidence.ExternalId, default);
                Assert.Equal(retained.Single(p => p != revised).Evidence.ExternalId,
                    await db.QuerySingleAsync<string>("SELECT external_id FROM read_model.position"));

                async Task AssertHistoryAsync()
                {
                    Assert.Equal(expected, await db.QueryAsync<string>("SELECT external_id FROM read_model.position ORDER BY external_id"));
                    var obsolete = CanonicalReads.Reference("position", publisher, 1, original.Evidence.ExternalId);
                    Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/sources/{obsolete}")).StatusCode);
                    foreach (var role in retained)
                    {
                        var person = await db.QuerySingleAsync<Guid>("SELECT person_id FROM read_model.position WHERE external_id = @key",
                            new { key = role.Evidence.ExternalId });
                        var proof = CanonicalReads.Reference("position", publisher, 2, role.Evidence.ExternalId);
                        var holder = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{person}");
                        Assert.Equal(second.Document.Sha256, holder.GetProperty("documentSha256").GetString());
                        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(ProofPath(holder))).StatusCode);
                        var timeline = Assert.Single(await ItemsAsync(http, $"/api/canonical/entities/{person}/chronology"));
                        Assert.Equal(proof, timeline.GetProperty("sourceReference").GetString());
                        Assert.Equal("unknown", timeline.GetProperty("temporalStatus").GetString());
                        Assert.Equal(JsonValueKind.Null, timeline.GetProperty("effectiveTo").ValueKind);
                        var legacy = await http.GetFromJsonAsync<JsonElement>($"/api/persons/{person}");
                        var exercise = Assert.Single(legacy.GetProperty("positions").EnumerateArray());
                        Assert.Equal(role.EffectiveFrom!.Value.ToString("yyyy-MM-dd"), exercise.GetProperty("startDate").GetString());
                        Assert.Equal(JsonValueKind.Null, exercise.GetProperty("endDate").ValueKind);
                        var edge = Assert.Single(await ItemsAsync(http, $"/api/canonical/graph/{person}/neighbors"));
                        var edgeId = edge.GetProperty("edgeId").GetInt64();
                        var graph = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/edges/{edgeId}/evidence?rootId={person}");
                        Assert.Equal(second.Document.Sha256, graph.GetProperty("proof").GetProperty("documentSha256").GetString());
                        var graphProof = CanonicalReads.Reference($"edge-{edgeId}", publisher, 2, role.Evidence.ExternalId);
                        foreach (var reference in new[] { proof, graphProof })
                            await AssertPublishedProofAsync(http, reference, second.Document.Sha256, role.Evidence.Locator);
                    }
                }
            });
        }

        async Task<ObservationSnapshot> EditionAsync(string rows)
        {
            var snapshot = await ReadRegisterAsync(clock, rows);
            return snapshot with
            {
                Source = publisher,
                Document = snapshot.Document with
                {
                    ExternalId = "council-editions",
                    Producer = "Collectivité fictive",
                    Url = "https://council.example.org/editions",
                    PublicKey = $"{publisher}:{snapshot.Document.Sha256}"
                }
            };
        }
    }

    private static async Task<ObservationSnapshot> ReadRegisterAsync(TestClock clock, string rows)
    {
        using var export = new Export(RegionalCsvHeader + rows, clock.Now);
        return await new RneRegionalCouncillorObservations(export, clock).ReadAsync(default);
    }

    private static async Task<ObservationSnapshot> ReadDirectoryAsync(TestClock clock, string rows)
    {
        using var export = new Export(rows, clock.Now);
        return await new IleDeFranceCouncillorObservations(export, clock).ReadAsync(default);
    }

    private static async Task<JsonElement[]> ItemsAsync(HttpClient http, string path) =>
        (await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray().ToArray();

    private static string ProofPath(JsonElement row) => $"/api/canonical/sources/{row.GetProperty("sourceReference").GetString()}";
}
