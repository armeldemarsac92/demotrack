using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class TerritorialMandateProjectionTests
{
    [PostgreSqlFact]
    public Task StableExportsPublishMandatesOnceAtTheirEffectiveDate() => WithDatabase(async (data, db) =>
    {
        var clock = new TestClock(new DateTimeOffset(2031, 7, 1, 12, 0, 0, TimeSpan.Zero));
        using var regional = new Export("""
            [{"id":1,"mandature":"2031-2037","prenom":"Lou","nom":"Exemple","date_debut_mandat":"2031-07-02"}]
            """, clock.Now);
        using var national = new Export("""
            Code de la région;Libellé de la région;Code de la section départementale;Nom de l'élu;Prénom de l'élu;Date de début du mandat;Libellé de la fonction;Date de début de la fonction
            11;Île-de-France;75;Exemple;Lou;2031-07-02;;
            """, clock.Now);
        var register = new RneRegionalCouncillorObservations(national, clock);
        var directory = new IleDeFranceCouncillorObservations(regional, clock);
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var planned = await register.ReadAsync(default);
        await PublishCouncilEditionAsync(store, projection, planned);
        await PublishCouncilEditionAsync(store, projection, await directory.ReadAsync(default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

        clock.Now = clock.Now.AddHours(12);
        await PublishCouncilEditionAsync(store, projection, await register.ReadAsync(default));
        await PublishCouncilEditionAsync(store, projection, await directory.ReadAsync(default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("unchanged", (await store.AcceptAsync(await register.ReadAsync(default), default)).Outcome);
        Assert.Equal("unchanged", (await store.AcceptAsync(planned, default)).Outcome);
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        var indexed = await db.ExecuteScalarAsync<bool>("SELECT to_regclass('knowledge.identity_publication_link') IS NOT NULL");
        if (indexed)
            Assert.Equal(1, await db.ExecuteAsync("DELETE FROM knowledge.identity_publication_link WHERE method = 'dated_mandate'"));
        await projection.RebuildAsync(planned.Source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        if (indexed)
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_publication_link
                JOIN knowledge.identity_publication_anchor USING (alias_id, canonical_id)
                WHERE method = 'dated_mandate' AND NOT can_form_cycle
                """));
    });

    [PostgreSqlFact]
    public Task RegionalMandateMatchesByAuthorityAndDayAndRetainsIndependentProofs() => WithDatabase(async (data, db) =>
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new TestClock(now);
        const string directory = """
            [{"id":1,"mandature":"2021-2028","prenom":"Alix","nom":"Exemple","date_debut_mandat":"2021-07-02","fonction_executif":"Secrétaire"},
             {"id":2,"mandature":"2021-2028","prenom":"Lou","nom":"Exemple","date_debut_mandat":"2021-07-02"},
             {"id":3,"mandature":"2021-2028","prenom":"Camille","nom":"Exemple","date_debut_mandat":"2021-07-02"}]
            """;
        const string national = """
            Code de la région;Libellé de la région;Code de la section départementale;Nom de l'élu;Prénom de l'élu;Date de début du mandat;Libellé de la fonction;Date de début de la fonction
            11;Île-de-France;75;Exemple;Alix;2021-07-02;Secrétaire;2021-09-01
            11;Île-de-France;75;Exemple;Lou;2021-07-03;;
            11;Île-de-France;75;Exemple;Camille;2021-07-02;;
            11;Île-de-France;77;Exemple;Camille;2021-07-02;;
            24;Centre-Val de Loire;28;Exemple;Lou;2021-07-02;;
            """;
        using var idfResponse = new Export(directory, now);
        using var rneResponse = new Export(national, now);
        var idf = await new IleDeFranceCouncillorObservations(idfResponse, clock).ReadAsync(default);
        var rne = await new RneRegionalCouncillorObservations(rneResponse, clock).ReadAsync(default);
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        await PublishAsync(idf);
        await PublishAsync(rne);

        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_link_evidence"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'dated_mandate' AND state = 'ambiguous'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.mandate_identity WHERE same_episode"));
        var pair = await db.QuerySingleAsync<(Guid Canonical, Guid Alias)>("SELECT canonical_id, alias_id FROM read_model.territorial_mandate_link_evidence");
        Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>(
            "SELECT DISTINCT canonical_id FROM read_model.independent_person_anchor WHERE alias_id = @Alias", new { pair.Alias }));
        var council = await db.QuerySingleAsync<(Guid Canonical, Guid Alias)>("SELECT canonical_id, alias_id FROM read_model.regional_council_identity_link_evidence");
        var graph = new GraphIdentityReads(db, null, default);
        Assert.Equal(council.Canonical, (await graph.ResolveAsync(council.Alias))?.Id);
        Assert.Equal(2, Assert.Single(await graph.ScopesAsync([(council.Canonical, "organization")], 0)).Members.Length);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT cardinality(members) FROM read_model.graph_incidence(@Canonical, 'person', 0)", new { pair.Canonical }));
        await using var api = await StartApiAsync(data);
        using var client = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
        using var page = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/entities/{pair.Canonical}/positions?limit=20"));
        var positions = page.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(4, positions.Length);
        var supported = Assert.Single(positions, item => item.GetProperty("supportingSource").GetString() == idf.Source);
        var witness = Assert.Single(supported.GetProperty("factEvidence").EnumerateArray());
        Assert.Equal(witness.GetProperty("revision").GetInt64(), supported.GetProperty("supportingRevision").GetInt64());
        Assert.Equal(witness.GetProperty("observationKey").GetString(), supported.GetProperty("supportingObservationKey").GetString());
        var episodeId = supported.GetProperty("factId").GetInt64();
        Assert.Equal(2, positions.Count(item => item.TryGetProperty("factId", out var fact) && fact.GetInt64() == episodeId));
        Assert.All(positions.Where(item => item.GetProperty("positionKind").GetString() == "elected_mandate"),
            item => Assert.Equal("day", item.GetProperty("effectiveFromPrecision").GetString()));

        using var neighbors = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/graph/{pair.Canonical}/neighbors?limit=20"));
        var links = neighbors.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, links.Length);
        var office = Assert.Single(links, item => item.GetProperty("relationshipType").GetString() == "HOLDS_OFFICE_AT");
        Assert.Equal(episodeId, office.GetProperty("factId").GetInt64());
        var edgeId = office.GetProperty("edgeId").GetInt64();
        using var evidence = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/graph/edges/{edgeId}/evidence?rootId={pair.Canonical}"));
        Assert.Single(evidence.RootElement.GetProperty("corroboratingProofs").EnumerateArray());

        using var councilNeighbors = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/graph/{council.Alias}/neighbors?limit=20"));
        Assert.Equal(8, councilNeighbors.RootElement.GetProperty("items").GetArrayLength());
        using var councilPositions = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/entities/{council.Canonical}/positions?limit=20"));
        Assert.Equal(9, councilPositions.RootElement.GetProperty("items").GetArrayLength());

        using var identity = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/entities/{pair.Alias}/identity"));
        Assert.Equal(pair.Canonical, identity.RootElement.GetProperty("canonicalId").GetGuid());
        var link = Assert.Single(identity.RootElement.GetProperty("links").EnumerateArray());
        Assert.Equal(2, link.GetProperty("documentaryProofs").GetArrayLength());

        // A second register for the same holder and day prevents choosing
        // either candidate. The original proof remains usable after withdrawal.
        var competitor = rne with
        {
            Source = "second-register",
            Document = rne.Document with
            {
                Producer = "Autre registre",
                Url = "https://register.example.org/elections",
                Sha256 = new string('d', 64),
                PublicKey = null
            }
        };
        await PublishAsync(competitor);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        Assert.Equal(pair.Alias, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        await store.WithdrawAsync(competitor.Source, "document", competitor.Document.ExternalId, default);
        Assert.Equal(pair.Canonical, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));

        // The new roster no longer asserts the function. Its previous observation remains historical.
        clock.Now = now.AddDays(1);
        using var correctionResponse = new Export(directory.Replace(",\"fonction_executif\":\"Secrétaire\"", "", StringComparison.Ordinal), clock.Now);
        var correction = await new IleDeFranceCouncillorObservations(correctionResponse, clock).ReadAsync(default);
        clock.Now = now.AddDays(2);
        var confirmed = await new IleDeFranceCouncillorObservations(idfResponse, clock).ReadAsync(default);
        Assert.Equal("unchanged", (await store.AcceptAsync(confirmed, default)).Outcome);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(correction, default));
        clock.Now = now.AddDays(3);
        correction = await new IleDeFranceCouncillorObservations(correctionResponse, clock).ReadAsync(default);
        await PublishAsync(correction);
        Assert.Equal("unchanged", (await store.AcceptAsync(correction, default)).Outcome);
        Assert.Equal((3, 1), await db.QuerySingleAsync<(int Current, int Previous)>("""
            SELECT count(*) FILTER (WHERE h.observation_id IS NULL)::int,
                   count(*) FILTER (WHERE h.observation_id IS NOT NULL AND p.position_kind = 'documented_position'
                       AND p.temporal_status = 'unknown' AND p.effective_to IS NULL)::int
            FROM read_model.position p LEFT JOIN ingestion.position_history h USING (observation_id)
            WHERE source = @Source
            """, new { correction.Source }));
        clock.Now = now.AddDays(4);
        var restored = await new IleDeFranceCouncillorObservations(idfResponse, clock).ReadAsync(default);
        await PublishAsync(restored);
        Assert.Equal("unchanged", (await store.AcceptAsync(restored, default)).Outcome);
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE source = @Source", new { restored.Source }));
        using var nationalCorrection = new Export(national.Replace("Exemple;Lou;2021-07-03", "Exemple;Lou;2021-07-02", StringComparison.Ordinal), clock.Now);
        var revisedNational = await new RneRegionalCouncillorObservations(nationalCorrection, clock).ReadAsync(default);
        await PublishAsync(revisedNational);
        // A changed key alone cannot identify a correction. Apply a cited
        // replacement to the same bytes and check replay on that receipt.
        var old = rne.Observations.OfType<PositionObservation>().Single(p => p.EffectiveFrom == new DateOnly(2021, 7, 3));
        var replacement = revisedNational.Observations.OfType<PositionObservation>()
            .Single(p => p.Evidence.Locator == old.Evidence.Locator);
        Assert.Equal(7, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE source = @Source", new { rne.Source }));
        const string prefix = "Canonical:PositionCorrections:0:";
        var settings = new ConfigurationManager
        {
            [prefix + "Source"] = revisedNational.Source,
            [prefix + "DocumentSha256"] = revisedNational.Document.Sha256,
            [prefix + "ObsoleteKey"] = old.Evidence.ExternalId,
            [prefix + "ReplacementKey"] = replacement.Evidence.ExternalId,
            [prefix + "Reference"] = "Rectificatif public du registre, ligne 3"
        };
        store = new SnapshotStore(data, settings);
        await PublishAsync(revisedNational);
        Assert.Equal("unchanged", (await store.AcceptAsync(revisedNational, default)).Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        var mandate = restored.Observations.OfType<PositionObservation>().First();
        await store.WithdrawAsync(idf.Source, "observation", mandate.Evidence.ExternalId, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.territorial_mandate_identity"));
        Assert.Equal(pair.Alias, await db.ExecuteScalarAsync<Guid>("SELECT entity_id FROM read_model.resolve_public_graph_node(@Alias)", new { pair.Alias }));
        Assert.Equal(6, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE source = @Source", new { rne.Source }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));

        // Another independent publisher can corroborate the council with the same official identifier.
        const string thirdSource = "regional-council-test-publisher";
        const string thirdUrl = "https://publisher.example.org/regions";
        var thirdKey = thirdSource + ":council";
        var third = new ObservationSnapshot(thirdSource,
            new ObservationDocument("regions", "1", "Autre organisme public", "Répertoire des régions", thirdUrl,
                "Licence ouverte 2.0", clock.Now, null, new string('a', 64)),
            [Council("11"), Council("24")],
            2, 0, new Dictionary<string, int> { ["organization"] = 2 });

        OrganizationObservation Council(string code) =>
            new(new ObservationEvidence(thirdKey + code, "Région " + code, "official_record",
                    DateOnly.FromDateTime(clock.Now.UtcDateTime), [thirdUrl], SourceRecordId: "record-" + code),
                thirdKey + code, "Conseil régional " + code, "regional_council", "public",
                null, [], ["insee:region:" + code])
            {
                IdentifierOrigin = new("collectivites", "record-" + code, IsOriginal: true)
            };

        await PublishAsync(third);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.regional_council_identity_link_evidence WHERE canonical_id = @Canonical
            """, new { council.Canonical }));
        using var registryProof = JsonDocument.Parse(await client.GetStringAsync($"/api/canonical/entities/{council.Alias}/identity"));
        Assert.Equal(council.Canonical, registryProof.RootElement.GetProperty("canonicalId").GetGuid());
        var registrations = registryProof.RootElement.GetProperty("links").EnumerateArray().ToArray();
        Assert.Equal(2, registrations.Length);
        Assert.All(registrations, link =>
        {
            Assert.Equal("insee:region", link.GetProperty("authority").GetString());
            Assert.Equal("11", link.GetProperty("identifier").GetString());
            Assert.Equal(2, link.GetProperty("sources").GetArrayLength());
        });
        await using var unrelated = await db.BeginTransactionAsync();
        await db.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('insee:region:24', 514))", transaction: unrelated);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.WithdrawAsync(thirdSource, "observation", "record-11", timeout.Token);
        await unrelated.RollbackAsync();
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.identity_candidate
            WHERE method = 'exact_regional_council' AND state = 'confirmed'
            """));

        async Task PublishAsync(ObservationSnapshot input)
        {
            var accepted = await store.AcceptAsync(input, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task CommitteeCorrectionAndWithdrawalKeepOtherFunctions() => WithDatabase(async (data, db) =>
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        const string header = "COLL_NOM;COLL_RATTACHEMENT_NOM;MEMBRE_NOM;MEMBRE_PRENOM;TYPE_ORGANE;DATE_DEBUT_MANDAT;DATE_FIN_MANDAT;FONCTION;DATE_DEBUT_FONCTION;DATE_FIN_FONCTION\n";
        const string first = "Morbihan énergies;Val-de-Lune;Exemple;Lou;Comité syndical;2021-01-01;;Délégué;2021-01-01;\n";
        const string second = "Morbihan énergies;Bellecomète;Exemple;Alix;Comité syndical;2021-01-01;;Délégué;2021-01-01;\n";
        using var response = new Export(header + first + second, now);
        var snapshot = await new MorbihanEnergiesCommitteeObservations(response, clock).ReadAsync(default);
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        await PublishAsync(snapshot);
        clock.Now = now.AddDays(1);
        using var response2 = new Export(header + second + first.Replace("Délégué;2021-01-01;", "Vice-président;2021-01-01;2025-01-01"), clock.Now);
        var correction = await new MorbihanEnergiesCommitteeObservations(response2, clock).ReadAsync(default);
        await PublishAsync(correction);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE temporal_status = 'ended' AND effective_to = DATE '2025-01-01'"));
        var withdrawn = correction.Observations.OfType<PositionObservation>().Single(p => p.TemporalStatus == "ended");
        await store.WithdrawAsync(snapshot.Source, "observation", withdrawn.Evidence.ExternalId, default);
        await projection.RebuildAsync(snapshot.Source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.published_identity WHERE kind = 'person'"));
        Assert.Equal("siren:255601106", await db.ExecuteScalarAsync<string>("SELECT registry_identifiers[1] FROM ingestion.organization_observation o JOIN read_model.published_identity i USING (observation_id)"));

        async Task PublishAsync(ObservationSnapshot input)
        {
            var accepted = await store.AcceptAsync(input, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision), default);
        }
    });

    [PostgreSqlFact]
    public Task RegionalCouncilWithdrawalRechecksThePromotedRepresentative() => WithDatabase(async (data, db) =>
    {
        const string publisher = "regional-council-publisher";
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        await PublishCouncilEditionAsync(store, projection, CouncilEdition("regional-register", "register", 'a',
            RegionalCouncil("register-11", "register-11", "11", true),
            RegionalCouncil("register-24", "register-24", "24", true)));
        await PublishCouncilEditionAsync(store, projection, CouncilEdition(publisher, "first", 'b',
            RegionalCouncil("x-first", "x", "11")) with
        { Overlapping = true }, "first");
        await PublishCouncilEditionAsync(store, projection, CouncilEdition(publisher, "second", 'c',
            RegionalCouncil("x-second", "x", "24"), RegionalCouncil("y", "y", "24")) with
        { Overlapping = true }, "second");

        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
        await store.WithdrawAsync(publisher, "observation", "x-first", default);

        Assert.Equal("insee:region:24", await db.QuerySingleAsync<string>("""
            SELECT proof.reference_id FROM knowledge.regional_council_identifier_proof proof
            JOIN knowledge.identity identity ON identity.id = proof.entity_id
            WHERE proof.source = @publisher AND identity.source_entity_id = 'x'
            """, new { publisher }));
        Assert.Empty(await db.QueryAsync<string>("SELECT reference_id FROM read_model.regional_council_identity_link_evidence"));
        Assert.Equal("superseded", await db.QuerySingleAsync<string>("""
            SELECT state FROM knowledge.identity_candidate
            WHERE method = 'exact_regional_council' AND reference_id = 'insee:region:11'
            """));
        Assert.Equal(new[] { "x-second", "y" }, await db.QueryAsync<string>("""
            SELECT observation.external_id
            FROM knowledge.identity_candidate candidate
            JOIN ingestion.observation observation ON observation.id = candidate.decision_observation_id
            WHERE candidate.method = 'exact_regional_council' AND candidate.state = 'ambiguous'
              AND candidate.reference_id = 'insee:region:24'
            ORDER BY observation.external_id
            """));
    });

    [PostgreSqlFact]
    public Task RegionalCouncilWithdrawalSupersedesDecisionsForCarriedKeys() => WithDatabase(async (data, db) =>
    {
        const string publisher = "regional-council-publisher";
        const string sharedKey = "shared-withdrawal";
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        await PublishCouncilEditionAsync(store, projection, CouncilEdition("regional-register", "register", 'a',
            RegionalCouncil("register-11", "register-11", "11", true),
            RegionalCouncil("register-24", "register-24", "24", true)));
        var first = RegionalCouncil("first", "first", "11");
        var second = RegionalCouncil("second", "second", "24");
        await PublishCouncilEditionAsync(store, projection, CouncilEdition(publisher, "published", 'b',
            first with { Evidence = first.Evidence with { WithdrawalAliases = [sharedKey], CarryWithdrawal = sharedKey } },
            second with { Evidence = second.Evidence with { WithdrawalAliases = [sharedKey], CarryWithdrawal = sharedKey } }));

        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
        await store.WithdrawAsync(publisher, "observation", "first", default);

        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
        Assert.Equal(new[] { "superseded", "superseded" }, await db.QueryAsync<string>("""
            SELECT state FROM knowledge.identity_candidate
            WHERE method = 'exact_regional_council' ORDER BY reference_id
            """));
    });

    [PostgreSqlFact]
    public Task RegionalCouncilDoesNotCorroborateCopiesOfTheSameLinkedDocument() => WithDatabase(async (data, db) =>
    {
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        foreach (var edition in new[]
        {
            CouncilEdition("regional-register", "archive-a", 'a', RegionalCouncil("register-11", "register-11", "11", true)),
            CouncilEdition("regional-publisher", "archive-b", 'b', RegionalCouncil("peer-11", "peer-11", "11"))
        })
        {
            var accepted = await store.AcceptAsync(edition, default);
            Assert.Equal("accepted", accepted.Outcome);
            // Both archives have preserved the same underlying source document.
            await db.ExecuteAsync("""
                WITH linked_document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES (@Source, 'shared-register', '1', 'Registre public', 'Répertoire des régions',
                        'https://register.example.org/regions', 'Licence ouverte 2.0', now(), repeat('c', 64))
                    RETURNING id
                )
                INSERT INTO ingestion.observation_document (observation_id, document_id)
                SELECT observation.id, linked_document.id FROM ingestion.observation observation CROSS JOIN linked_document
                WHERE observation.batch_id = @BatchId
                """, new { edition.Source, accepted.BatchId });
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, edition.Source, accepted.Revision), default);
        }

        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.regional_council_identifier_proof"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'exact_regional_council' AND state = 'confirmed'
            """));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
    });

    [PostgreSqlFact]
    public Task OppositeRegistrationsCannotBeEachOthersRepresentative() => WithDatabase(async (data, db) =>
    {
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        var register = new RegisterEntry("registre-officiel", "office-27", true);
        await PublishCouncilEditionAsync(store, projection, CouncilEdition("council-a", "one", 'a',
            RegionalCouncil("first", "one", "11", true) with { OfficialId = register with { IsPrimary = false } }));
        await PublishCouncilEditionAsync(store, projection, CouncilEdition("council-b", "two", 'b',
            RegionalCouncil("second", "two", "11") with { OfficialId = register }));

        const string visible = "SELECT count(*) FROM read_model.organization_registration_links";
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(visible));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity_candidate WHERE state = 'ambiguous'"));
        await projection.RebuildAsync("council-a", default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(visible));

        await store.WithdrawAsync("council-b", "observation", "second", default);
        await PublishCouncilEditionAsync(store, projection, CouncilEdition("council-c", "three", 'c',
            RegionalCouncil("third", "three", "11")));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(visible));
    });

    [PostgreSqlFact]
    public Task ExclusionBetweenRegionalAliasesBlocksTheIndirectPath() => WithDatabase(async (data, db) =>
    {
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        foreach (var source in "abc")
            await PublishCouncilEditionAsync(store, projection, CouncilEdition("council-" + source, "one", source,
                RegionalCouncil("record", "council", "11", source == 'a')));

        const string pair = """
            [{"kind":"organization","left":{"source":"council-b","sourceEntityId":"council"},
              "right":{"source":"council-c","sourceEntityId":"council"}}]
            """;
        const string visible = "SELECT count(*) FROM read_model.organization_registration_links";
        var exclusions = new IdentityExclusions(data);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>(visible));
        Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(pair), default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(visible));
        Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(pair), default));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>(visible));
    });

    private static ObservationSnapshot CouncilEdition(string source, string edition, char fingerprint, params OrganizationObservation[] councils) =>
        new(source, new ObservationDocument(edition, "1", source, "Répertoire des régions", $"https://{source}.example.org/{edition}",
            "Licence ouverte 2.0", DateTimeOffset.UtcNow, null, new string(fingerprint, 64)),
            councils.Select(council => council with
            {
                IdentifierOrigin = council.IdentifierOrigin ?? new AttestationOrigin("authority:" + source, council.Evidence.ExternalId, true)
            }).ToArray(),
            councils.Length, 0, new Dictionary<string, int> { ["organization"] = councils.Length });

    private static OrganizationObservation RegionalCouncil(string externalId, string entityId, string code, bool authority = false) =>
        new(new ObservationEvidence(externalId, "Région " + code, "official_record", new DateOnly(2026, 12, 1), []),
            entityId, "Conseil régional " + code, "regional_council", "public", null, [], ["insee:region:" + code],
            RegistryAuthority: authority);

    private static async Task PublishCouncilEditionAsync(SnapshotStore store, IdentityProjection projection, ObservationSnapshot edition, string scope = "")
    {
        var accepted = await store.AcceptAsync(edition, default, scope: scope);
        Assert.Equal("accepted", accepted.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, edition.Source, accepted.Revision), default);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Export(string body, DateTimeOffset updated) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StringContent(body);
            content.Headers.LastModified = updated;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
