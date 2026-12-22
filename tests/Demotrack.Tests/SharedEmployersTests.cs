using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class SharedEmployersTests
{
    [PostgreSqlFact]
    public Task RegroupeLesEmploisAttestesEtRetireLesPreuvesIndependamment() => WithDatabase(async (dataSource, db) =>
    {
        const string firstSiren = "123456782";
        const string secondSiren = "987654324";
        var date = new DateOnly(2026, 1, 2);
        var projection = new IdentityProjection(dataSource);
        var store = new SnapshotStore(dataSource);
        ObservationEvidence Evidence(string key, string? locator = null, string? record = null) =>
            new(key, locator ?? key, "official_record", date, [], SourceRecordId: record ?? key);
        ObservationDocument Document(string source, string url, char digest) =>
            new(source, $"fixture-{digest}", "Test", "Qualification", url, "Test", DateTimeOffset.UtcNow,
                date, new string(digest, 64));
        async Task Publish(string source, ObservationDocument document, Observation[] observations, string scope = "")
        {
            await using var tx = await db.BeginTransactionAsync();
            var snapshot = new ObservationSnapshot(source, document, observations, observations.Length, 0,
                new Dictionary<string, int>())
            {
                RegisterCheck = scope.Length > 0 ? new(scope, "checked", "5710", AdministrativeState: "A") : null
            };
            var accepted = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, null, default);
            Assert.Equal("accepted", accepted.Outcome);
            var batch = accepted.BatchId!.Value;
            await tx.CommitAsync();
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, source, accepted.Revision), default);
        }
        OrganizationObservation RegisterProof(string key, string siren) => new(Evidence(key), key, "Service " + key,
            "administrative_service", "public", null, [], ["siren:" + siren])
        { IdentifierOrigin = new("annuaire", key, true) };
        OrganizationObservation Employer(string key, string siren) => new(Evidence(key, key, key), key, "Atelier " + key,
            "documented_organization", "private", null, [], ["siren:" + siren])
        { IdentifierOrigin = new("employeur", key, true) };
        PositionObservation Job(string key, string person, string employer, string kind = "employment") =>
            new(Evidence(key, employer, employer), person, employer, "=Fonction", kind, "ended", date.AddYears(-2), date.AddYears(-1));
        await Publish("dila", Document("dila", "https://example.test/annuaire", 'a'),
        [
            RegisterProof("service-a", firstSiren), RegisterProof("service-b", secondSiren),
            new PersonObservation(Evidence("worker-a"), "worker-a", "Camille", "Exemple"),
            new PersonObservation(Evidence("worker-b"), "worker-b", "Sacha", "Exemple"),
            new PersonObservation(Evidence("homonym"), "homonym", "Camille", "Exemple"),
            new PositionObservation(Evidence("public-a"), "worker-a", "service-a", "Direction", "administrative_assignment", "observed_current"),
            new PositionObservation(Evidence("public-b"), "worker-b", "service-b", "Direction", "administrative_assignment", "observed_current"),
            Employer("employer-a", firstSiren), Employer("employer-b", secondSiren),
            .. Enumerable.Range(1, 49).Select(index => Job($"job-a-{index}", "worker-a", "employer-a")),
            Job("job-a-other", "worker-b", "employer-a"), Job("homonym-job", "homonym", "employer-a"),
            Job("job-b-first", "worker-a", "employer-b"), Job("job-b-second", "worker-b", "employer-b"),
            Employer("employer-declared", secondSiren) with
            { Evidence = Evidence("employer-declared") with { AssertionKind = "declaration" } },
            Job("job-b-declared", "worker-a", "employer-declared") with
            { Evidence = Evidence("job-b-declared", "employer-declared", "employer-declared") with { AssertionKind = "declaration" }, TemporalConflict = true },
            Job("other-document", "worker-a", "employer-a"),
            Job("other-record", "worker-a", "employer-a") with { Evidence = Evidence("other-record", "employer-a", "other") },
            Job("other-locator", "worker-a", "employer-a") with { Evidence = Evidence("other-locator", "other", "employer-a") },
            Employer("copy", firstSiren) with { IdentifierOrigin = new("registre", firstSiren, true) },
            Job("republished", "worker-b", "copy"),
            Job("mere-affiliation", "worker-a", "employer-b", "professional_affiliation")
        ]);
        // Same lot, record and locator, but the job and number belong to different documents.
        await db.ExecuteAsync("""
            WITH piece AS (
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                VALUES ('dila', 'page', '1', 'Test', 'Annexe', 'https://example.test/page', 'Test', now(), repeat('d', 64))
                RETURNING id
            )
            INSERT INTO ingestion.observation_document (observation_id, document_id)
            SELECT o.id, piece.id FROM ingestion.observation o CROSS JOIN piece WHERE o.external_id = 'other-document'
            """);
        foreach (var (siren, digest) in new[] { (firstSiren, 'b'), (secondSiren, 'c') })
        {
            var key = "entreprises:siren:" + siren;
            await Publish("entreprises", Document("entreprises", "https://recherche-entreprises.api.gouv.fr/search?q=" + siren, digest),
            [new OrganizationObservation(Evidence(key, "$.results[0]"), key, "Unité " + siren,
                "legal_unit", "private", null, [], ["siren:" + siren], SirenEvidence: SirenEvidence.Register)
                { IdentifierOrigin = new("registre", key, true) }], siren);
        }

        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/canonical/shared-employers";
        async Task<JsonElement> Get(string query = "") => await http.GetFromJsonAsync<JsonElement>(path + query);
        static JsonElement[] Items(JsonElement result) => result.GetProperty("items").EnumerateArray().ToArray();
        static JsonElement[] Positions(JsonElement group) => group.GetProperty("positions").EnumerateArray().ToArray();
        var first = await Get("?limit=1");
        var item = Assert.Single(Items(first));
        var next = first.GetProperty("next").GetString();
        Assert.NotNull(next);
        var following = Assert.Single(Items(await Get("?limit=1&after=" + next))).GetProperty("id").GetGuid();
        Assert.NotEqual(item.GetProperty("id").GetGuid(), following);
        Assert.Equal(following, Assert.Single(Items(await Get("?limit=1&page=2"))).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path + "?page=2&after=" + next)).StatusCode);
        var group = Assert.Single(Items(await Get("?q=" + firstSiren)));
        Assert.Equal(2, group.GetProperty("personCount").GetInt32());
        Assert.Equal(48, Positions(group).Length);
        Assert.Equal(2, Positions(group).Take(2).Select(position => position.GetProperty("person").GetProperty("id").GetGuid()).Distinct().Count());
        var supports = Positions(group)[0].GetProperty("corroboration").EnumerateArray().ToArray();
        Assert.Contains(supports, proof => proof.GetProperty("evidenceRole").GetString() == "responsibility");
        Assert.Contains(supports, proof => proof.GetProperty("evidenceRole").GetString() == "employer");
        var proofReference = Positions(group)[0].GetProperty("position").GetProperty("sourceReference").GetString();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + proofReference)).StatusCode);
        var employer = group.GetProperty("id").GetString();
        var positionAfter = group.GetProperty("positionsNext").GetInt32();
        var detail = $"?q={firstSiren}&employer={employer}&positionAfter={positionAfter}";
        var tail = Positions(Assert.Single(Items(await Get(detail))));
        Assert.Equal(2, tail.Length);
        Assert.Equal(50, Positions(group).Concat(tail).Select(row => row.GetProperty("position")
            .GetProperty("evidenceId").GetInt64()).Distinct().Count());
        Assert.Empty(Items(await Get($"?q={firstSiren}&employer={employer}&positionAfter=100")));
        var conflicted = Assert.Single(Items(await Get("?q=" + secondSiren)));
        Assert.Contains(Positions(conflicted), position => position.GetProperty("position").GetProperty("temporalConflict").GetBoolean());
        Assert.Equal(2, Items(await Get("?q=Camille")).Length);
        Assert.Equal(2, Items(await Get("?q=Unité")).Length);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path + "?q=x")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path + "?positionAfter=1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path + "?employer=" + employer + "&after=" + next)).StatusCode);

        using var groupExport = await http.GetAsync(path + "/export?limit=1");
        Assert.Equal(next, Assert.Single(groupExport.Headers.GetValues("X-Next-Cursor")));
        using var detailExport = await http.GetAsync(path + $"/export?employer={employer}");
        Assert.Equal("48", Assert.Single(detailExport.Headers.GetValues("X-Next-Cursor")));
        using var jsonExport = await http.GetAsync(path + "/export" + detail + "&format=json");
        Assert.Equal(HttpStatusCode.OK, jsonExport.StatusCode);
        Assert.True(jsonExport.Headers.CacheControl!.NoStore);
        Assert.Equal("attachment", jsonExport.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(2, Positions(Assert.Single(Items(await jsonExport.Content.ReadFromJsonAsync<JsonElement>()))).Length);
        using var csvExport = await http.GetAsync(path + "/export" + detail + "&format=csv");
        var csv = await csvExport.Content.ReadAsStringAsync();
        Assert.Contains("'=Fonction", csv);
        Assert.Contains("corroboration", csv);
        Assert.Contains("employment", csv);
        using var legacy = await http.GetAsync("/api/shared-employers?page=1&pageSize=1");
        var legacyPage = await legacy.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(legacyPage.GetProperty("hasMore").GetBoolean());
        Assert.Single(Items(legacyPage));

        // A contested period can be shown beside a documented position.
        // On its own it cannot establish a second worker at this employer.
        await store.WithdrawAsync("dila", "observation", "job-b-first", default);
        Assert.Empty(Items(await Get("?q=" + secondSiren)));
        await store.WithdrawAsync("dila", "observation", "job-a-1", default);
        Assert.Single(Positions(Assert.Single(Items(await Get(detail)))));
        Assert.Single(Items(await Get()));
        await store.WithdrawAsync("dila", "observation", "public-b", default);
        Assert.Empty(Items(await Get()));
        var redacted = await Get("/export?format=json");
        Assert.Empty(Items(redacted));
    });

    [PostgreSqlFact]
    public Task ReunitUneCollaborationOfficielleEtDeclareeAvecLeursPreuves() => WithDatabase(async (dataSource, db) =>
    {
        const string employerId = "PA999991", declarantId = "PA999992", officialId = "PA999993";
        const string source = "hatvp-parliament-proofs", uuid = "00000000-0000-4000-8000-000000000017";
        const string filingLocator = "/declarations/declaration[1]";
        var collected = new DateTimeOffset(2026, 3, 3, 8, 0, 0, TimeSpan.Zero);
        var date = new DateOnly(2024, 7, 8);
        var store = new SnapshotStore(dataSource);
        var projection = new IdentityProjection(dataSource);
        async Task<Guid> Publish(ObservationSnapshot edition)
        {
            var accepted = await store.AcceptAsync(edition with { MinimumCoverage = new Dictionary<string, int>() }, default);
            Assert.Equal("accepted", accepted.Outcome);
            var batch = accepted.BatchId!.Value;
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, edition.Source, accepted.Revision), default);
            return batch;
        }
        SourceDocument Document(string sourceName, string url, string filename, char digest) =>
            new(sourceName + "-emploi-exemple", sourceName, "Qualification", sourceName + "-emploi-exemple", url,
                "Qualification", collected.ToString("O"), collected.ToString("O"), filename, "Licence ouverte", new string(digest, 64));
        string ActorPath(string actorId) => $"json/acteur/{actorId}.json#$.acteur";
        AssembleeActor Actor(string id, string name) => new(id, name, "Exemple", ActorPath(id) + ".etatCivil.ident", null, null);
        var actors = new[] { Actor(employerId, "Employeur"), Actor(declarantId, "Camille"), Actor(officialId, "Sacha") };
        var chamber = new AssembleeBody("PO999991", "Assemblée nationale", "ASSEMBLEE", "json/organe/PO999991.json#$.organe");
        var mandates = actors.Select((actor, index) => new AssembleeMandate($"PM99999{index + 1}", actor.ExternalId,
            chamber.ExternalId, chamber.Type, "Député", date, null, null, ActorPath(actor.ExternalId) + ".mandats.mandat[0]")).ToArray();
        var mention = new ParliamentaryCollaboration(employerId, mandates[0].ExternalId, chamber.ExternalId,
            "Sacha", "Exemple", date, date.AddMonths(1), mandates[0].Locator + ".collaborateurs.collaborateur");
        var assembly = AssembleeObservations.Map(new AssembleeSnapshot(Document("assemblee", AssembleeConnector.ExportUrl, "amo.json.zip", 'a'),
            actors, [chamber], mandates, [mention], actors.Length, 0, 0, collected.ToString("O")));
        var collaboration = Assert.Single(assembly.Observations.OfType<PositionObservation>(), position => position.PositionKind == "parliamentary_collaboration");
        // The fixture uses an already identified worker instead of an unconfirmed mention.
        await Publish(assembly with
        {
            Observations = assembly.Observations.Select(observation => observation == collaboration
            ? collaboration with { PersonKey = "assemblee:person:" + officialId } : observation).ToArray()
        });

        HatvpField Field(string value, string name) => new(value, $"{filingLocator}/{name}");
        var row = filingLocator + "/activProfCinqDerniereDto/items[1]/items[1]";
        var september = new DateTime(2024, 9, 1);
        var october = new DateTime(2024, 10, 1);
        var employment = new HatvpActivity("professional", new("Collaboratrice parlementaire", row + "/description"),
            new("Employeur Exemple", row + "/employeur"),
            new("01/09/2024", "2024-09-01", "day", september, september),
            new("01/10/2024", "2024-10-01", "day", october, october), null, row);
        var filing = new HatvpDeclaration(Field(uuid, "uuid"), Field("1", "declarationVersion"),
            Field("DI", "general/typeDeclaration/id"), null, new("01/10/2024", "2024-10-01", "day", october, october),
            Field("Camille", "general/declarant/prenom"), Field("Exemple", "general/declarant/nom"),
            null, null, null, null, null, null, null, null, null, filingLocator, [employment]);
        var export = Document("hatvp", HatvpConnector.ExportUrl, "declarations.xml", 'b');
        var exportBatch = await Publish(HatvpObservations.BuildSnapshot(new HatvpSnapshot(export, collected, [filing], 1, 0, 0, 0), default));
        Task<long> Archive(string key, string url, char digest) => db.QuerySingleAsync<long>("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
            VALUES (@source, @key, '1', 'HATVP', 'Preuve parlementaire', @url, 'Licence ouverte', now(), @sha) RETURNING id
            """, new { source, key, url, sha = new string(digest, 64) });
        var reference = new HatvpParliamentReference("assemblee:person:" + declarantId, "https://www.hatvp.fr/pages_nominatives/exemple",
            "deputee-exemple.xml", "csv:row:2");
        var indexId = await Archive("hatvp:parliament-references:liste.csv:" + new string('c', 64), HatvpParliamentReferences.ListUrl, 'c');
        var xmlId = await Archive("hatvp:parliament-xml:" + new string('d', 64), "https://www.hatvp.fr/livraison/dossiers/" + reference.XmlFilename, 'd');
        await db.ExecuteAsync("""
            INSERT INTO ingestion.hatvp_parliament_index (source, document_id, observed_at) VALUES (@source, @indexId, now());
            INSERT INTO ingestion.hatvp_parliament_reference (id, actor_key, dossier_url, xml_filename, last_index_id, active_since)
            VALUES (@Id, @ActorId, @DossierUrl, @XmlFilename, @indexId, now());
            INSERT INTO ingestion.hatvp_parliament_index_entry (index_id, reference_id, locator) VALUES (@indexId, @Id, @Locator);
            INSERT INTO ingestion.hatvp_parliament_xml_proof (reference_id, document_id, declaration_id, declaration_version)
            VALUES (@Id, @xmlId, @uuid, '1');
            UPDATE ingestion.hatvp_parliament_reference
            SET check_revision = 1, outcome = 'checked', checked_at = now(), xml_document_id = @xmlId, proved_at = now(),
                valid_until = now() + interval '45 days', checked_export_batch_id = @exportBatch, checked_export_matched = true
            WHERE id = @Id;
            """, new
        {
            source,
            reference.Id,
            reference.ActorId,
            reference.DossierUrl,
            reference.XmlFilename,
            reference.Locator,
            indexId,
            xmlId,
            uuid,
            exportBatch
        });
        Assert.True(await projection.RebuildAsync(source, default));

        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/canonical/shared-employers";
        Assert.Single(await db.QueryAsync<long>("SELECT observation_id FROM ingestion.public_parliamentary_collaboration"));
        Assert.Single(await db.QueryAsync<long>("SELECT observation_id FROM read_model.declared_parliamentary_employment"));
        Assert.Single(await db.QueryAsync<Guid>("SELECT canonical_id FROM read_model.current_person_link"));
        var item = Assert.Single((await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray());
        Assert.Equal(2, item.GetProperty("personCount").GetInt32());
        var positions = item.GetProperty("positions").EnumerateArray().ToArray();
        var declared = Assert.Single(positions, position => position.GetProperty("relationType").GetString() == "declared-parliamentary-employment");
        var official = Assert.Single(positions, position => position.GetProperty("relationType").GetString() == "official-parliamentary-employment");
        Assert.False(official.GetProperty("position").GetProperty("temporalConflict").GetBoolean());
        var citations = declared.GetProperty("corroboration").EnumerateArray().ToArray();
        Assert.Equal(2, citations.Count(proof => proof.GetProperty("source").GetString() == source));
        Assert.Distinct(citations.Select(proof => (proof.GetProperty("documentSha256").GetString(),
            proof.GetProperty("locator").GetString(), proof.GetProperty("sourceReference").GetString())));
        var primary = declared.GetProperty("position").GetProperty("sourceReference").GetString();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + primary)).StatusCode);
        var archive = await http.GetFromJsonAsync<JsonElement>("/api/shared-employers/export");
        var roles = Assert.Single(archive.GetProperty("items").EnumerateArray()).GetProperty("positions").EnumerateArray();
        var legacyRole = Assert.Single(roles, role => role.GetProperty("relationType").GetString() == "declared-parliamentary-collaboration");
        var sourceProof = legacyRole.GetProperty("sources")[0];
        Assert.Equal(reference.DossierUrl, sourceProof.GetProperty("recordUrl").GetString());
        Assert.Equal("2024-10-01", sourceProof.GetProperty("filedAt").GetString());
        Assert.Equal(uuid, sourceProof.GetProperty("externalId").GetString());
        await store.WithdrawAsync("assemblee", "observation", collaboration.Evidence.ExternalId, default);
        Assert.Empty((await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").EnumerateArray());
    });
}
