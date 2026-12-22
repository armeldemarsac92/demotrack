using System.Globalization;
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

public sealed class PublicContractTests
{
    private static readonly DateTimeOffset JanuaryRelease = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public Task PreJournalReplayRepairsOnlyTheRequestedEditionAndNeverRestoresAWithdrawnMonth() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var market = ("market-1", 'a', 100m);
            var year = await AcceptEditionAsync(store, "2022", JanuaryRelease, 'a', market);
            var month = await AcceptEditionAsync(store, "2022-01", JanuaryRelease, 'b', market);
            await AcceptEditionAsync(store, "2022-02", JanuaryRelease, 'c', market);
            var third = await AcceptEditionAsync(store, "2022-03", JanuaryRelease, 'd', market);
            await db.ExecuteAsync("""
                DELETE FROM events.outbox USING events.event_journal AS journal
                WHERE outbox.event_id = journal.event_id AND journal.source = 'decp';
                DELETE FROM events.event_journal WHERE source = 'decp';
                """);
            await store.WithdrawAsync(DecpConnector.Source, "document", "archive:decp:2022-02", default);

            await using var tx = await db.BeginTransactionAsync();
            await PublicContracts.Journal.RecoverAsync(db, tx, default, month.BatchId);
            Assert.Equal([month.BatchId!.Value], await PendingAsync());
            await PublicContracts.Journal.RecoverAsync(db, tx, default);
            Assert.Equal([month.BatchId.Value, third.BatchId!.Value], await PendingAsync());
            await PublicContracts.Journal.RecoverAsync(db, tx, default, year.BatchId);
            Assert.Equal([year.BatchId!.Value, month.BatchId.Value, third.BatchId.Value], await PendingAsync());
            await tx.CommitAsync();

            Task<IEnumerable<Guid>> PendingAsync() => db.QueryAsync<Guid>("""
                SELECT import_id FROM events.event_journal JOIN events.outbox USING (event_id)
                WHERE source = 'decp' ORDER BY revision
                """, transaction: tx);
        });

    [PostgreSqlFact]
    public Task MonthlyCorrectionAndWithdrawalKeepEvidenceFromTheYearAndOtherMonths() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var original = ("market-1", 'a', 100m);
            var januaryRelease = new DateTimeOffset(2022, 2, 1, 0, 0, 0, TimeSpan.Zero);
            var annual = await AcceptEditionAsync(store, "2022", januaryRelease.AddYears(1), 'd', original);
            Assert.Empty(await ReadEvidenceAsync());
            await ProjectAsync(projection, annual);
            var annualBatch = annual.BatchId!.Value;

            var january = await AcceptEditionAsync(store, "2022-01", januaryRelease, 'a', original);
            await ProjectAsync(projection, january);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string contracts = "/api/canonical/contracts";
            var market = Assert.Single((await http.GetFromJsonAsync<JsonElement>(contracts)).GetProperty("items").EnumerateArray());
            var marketUrl = $"{contracts}/{market.GetProperty("contractKey").GetString()}";
            var version = Assert.Single((await http.GetFromJsonAsync<JsonElement>(marketUrl)).GetProperty("items").EnumerateArray());
            var evidenceUrl = $"{marketUrl}/versions/{version.GetProperty("versionKey").GetString()}/evidence";
            var evidence = await http.GetFromJsonAsync<JsonElement>(evidenceUrl);
            Assert.Equal([("2022", "$.marches[0]"), ("2022-01", "$.marches.marche[0]")],
                evidence.GetProperty("items").EnumerateArray().Select(item =>
                    (item.GetProperty("publicationScope").GetString(), item.GetProperty("locator").GetString())));

            var february = await AcceptEditionAsync(store, "2022-02", januaryRelease.AddMonths(1), 'b', original);
            await ProjectAsync(projection, february);
            var februaryBatch = february.BatchId!.Value;
            Assert.Equal([(annualBatch, 100m), (january.BatchId!.Value, 100m), (februaryBatch, 100m)], await ReadEvidenceAsync());

            var corrected = await AcceptEditionAsync(store, "2022-01", januaryRelease.AddMonths(1).AddDays(1), 'c',
                ("market-1", 'b', 120m));
            await ProjectAsync(projection, corrected);
            var correctedBatch = corrected.BatchId!.Value;
            (Guid, decimal)[] expected = [(annualBatch, 100m), (februaryBatch, 100m), (correctedBatch, 120m)];
            Assert.Equal(expected, await ReadEvidenceAsync());

            var modificationKey = await db.QuerySingleAsync<string>("""
                SELECT modification.modification_key
                FROM read_model.public_contract_modification AS modification
                JOIN read_model.public_contract_evidence AS evidence USING (observation_id)
                WHERE evidence.batch_id = @correctedBatch
                """, new { correctedBatch });
            await store.WithdrawAsync(DecpConnector.Source, "observation", modificationKey, default);

            Assert.Equal(expected, await ReadEvidenceAsync());
            Assert.Equal([annualBatch, februaryBatch], await db.QueryAsync<Guid>("""
                SELECT evidence.batch_id
                FROM read_model.public_contract_modification
                JOIN read_model.public_contract_evidence AS evidence USING (observation_id)
                ORDER BY evidence.revision
                """));
            Assert.Equal([annualBatch, februaryBatch], await db.QueryAsync<Guid>("""
                SELECT evidence.batch_id
                FROM read_model.public_contract_party AS party
                JOIN read_model.public_contract_evidence AS evidence USING (observation_id)
                WHERE party.modification_key IS NOT NULL
                ORDER BY evidence.revision
                """));

            await store.WithdrawAsync(DecpConnector.Source, "document", "archive:decp:2022-02", default);
            Assert.Equal([(annualBatch, 100m), (correctedBatch, 120m)], await ReadEvidenceAsync());

            Task<IEnumerable<(Guid, decimal)>> ReadEvidenceAsync() => db.QueryAsync<(Guid, decimal)>("""
                SELECT batch_id, amount FROM read_model.public_contract_evidence ORDER BY revision
                """);
        });

    [PostgreSqlFact]
    public Task ReplacementOmittingAContractLeavesThePriorEditionPublic() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var accepted = await AcceptEditionAsync(store, "2026-01", JanuaryRelease, 'a',
                ("market-1", 'a', 100m), ("market-2", 'a', 200m));
            await ProjectAsync(new IdentityProjection(dataSource), accepted);

            var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
                AcceptEditionAsync(store, "2026-01", JanuaryRelease.AddDays(1), 'b', ("market-1", 'b', 120m)));
            Assert.Contains("omet", failure.Message);
            var batchId = accepted.BatchId!.Value;
            Assert.Equal([(batchId, "market-1"), (batchId, "market-2")], await db.QueryAsync<(Guid, string)>("""
                SELECT batch_id, market_id FROM read_model.public_contract_evidence ORDER BY market_id
                """));
        });

    [PostgreSqlFact]
    public Task SupplierOfAModificationIsFindableUntilItsOnlyProofIsWithdrawn() =>
        WithDatabase(async (dataSource, _) =>
        {
            var store = new SnapshotStore(dataSource);
            var edition = await AcceptEditionAsync(store, "2026-01", JanuaryRelease, 'a', ("market-1", 'a', 100m));
            await ProjectAsync(new IdentityProjection(dataSource), edition);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            const string id = "decp:organization:siren:552100554";
            const string profile = "/api/organizations/" + id;
            const string search = "/api/search?q=552100554";
            var result = Assert.Single((await http.GetFromJsonAsync<JsonElement>(search)).GetProperty("items").EnumerateArray());
            Assert.Equal(id, result.GetProperty("id").GetString());
            var supplier = await http.GetFromJsonAsync<JsonElement>(profile);
            var source = supplier.GetProperty("sources")[0].GetProperty("sourceReference").GetString();
            var contracts = await http.GetFromJsonAsync<JsonElement>(profile + "/contracts");
            var version = Assert.Single(contracts.GetProperty("items").EnumerateArray());
            Assert.Equal("modificationSupplier", version.GetProperty("roles")[0].GetString());
            var proof = "/api/canonical/sources/" + source;
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(proof)).StatusCode);

            const string bySiren = "/api/canonical/contracts?identifierType=SIREN&identifier=552100554";
            Assert.Single((await http.GetFromJsonAsync<JsonElement>(bySiren)).GetProperty("items").EnumerateArray());
            await store.WithdrawAsync(DecpConnector.Source, "observation", "552100554", default);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(bySiren)).GetProperty("items").EnumerateArray());
            Assert.Single((await http.GetFromJsonAsync<JsonElement>(profile + "/contracts")).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(proof)).StatusCode);

            await store.WithdrawAsync(DecpConnector.Source, "observation", id, default);

            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(profile)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(proof)).StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(search)).GetProperty("items").EnumerateArray());
            var retained = await http.GetFromJsonAsync<JsonElement>("/api/canonical/contracts");
            Assert.Single(retained.GetProperty("items").EnumerateArray());
        });

    [PostgreSqlFact]
    public Task SupplierOfAModificationKeepsOneRegisterRequestUntilBothMonthlyEditionsAreWithdrawn() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "552100554";
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var contract = ("market-1", 'a', 100m);
            var january = await AcceptEditionAsync(store, "2026-01", JanuaryRelease, 'a', contract);
            await ProjectAsync(projection, january);

            var admitted = await ReadRequestAsync();
            Assert.Equal(january.BatchId, admitted.AdmittedBatch);
            Assert.NotNull(admitted.NextAttemptAt);

            var february = await AcceptEditionAsync(store, "2026-02", JanuaryRelease.AddMonths(1), 'b', contract);
            await ProjectAsync(projection, february);
            Assert.NotNull((await ReadRequestAsync()).NextAttemptAt);

            await store.WithdrawAsync(DecpConnector.Source, "document", "archive:decp:2026-01", default);
            var remaining = await ReadRequestAsync();
            Assert.NotNull(remaining.AdmittedBatch);
            Assert.NotNull(remaining.NextAttemptAt);
            Assert.Equal(february.BatchId!.Value, await db.QuerySingleAsync<Guid>("""
                SELECT batch_id FROM knowledge.directory_sponsor WHERE source = 'decp' AND siren = @siren
                """, new { siren }));

            var url = await db.QuerySingleAsync<string>(
                "SELECT url FROM ingestion.document WHERE source = 'decp' AND external_id = 'archive:decp:2026-02'");
            await store.WithdrawAsync(DecpConnector.Source, "document", url, default);
            var withdrawn = await ReadRequestAsync();
            Assert.Equal("withdrawn", withdrawn.Outcome);
            Assert.Null(withdrawn.NextAttemptAt);

            Task<(Guid? AdmittedBatch, DateTime? NextAttemptAt, string? Outcome)> ReadRequestAsync() =>
                db.QuerySingleAsync<(Guid?, DateTime?, string?)>("""
                    SELECT event.import_id, request.next_attempt_at, request.outcome
                    FROM knowledge.enrichment_request AS request
                    LEFT JOIN events.event_journal AS event ON event.event_id = request.admission_event_id AND event.source = 'decp'
                    WHERE request.kind = 'entreprises' AND request.request_key = @siren
                    """, new { siren });
        });

    [PostgreSqlFact]
    public Task ContractPartySupportsTheDirectoryFromAnyPublisherAndWithdrawalStaysScoped() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string otherPublisher = "other-contract-publisher";
            const string siren = "552100554";
            const string buyerKey = "decp:organization:siret:73282932000074";
            const string holderKey = "other:organization:552100554";
            const string contracts = "/api/canonical/contracts";
            const string bySiren = contracts + "?identifierType=SIREN&identifier=" + siren;
            const string bySiret = contracts + "?identifierType=SIRET&identifier=73282932000074";
            const string legacy = "/api/organizations/" + holderKey;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var market = ("market-1", 'a', 100m);
            var other = await AcceptEditionFromAsync(store, otherPublisher, "2026-01", JanuaryRelease, 'a', market);
            // Supply a native party key that cannot be derived from the contract key or its locator.
            await db.ExecuteAsync("""
                UPDATE ingestion.public_contract_party
                SET observation_key = 'native-party:' || party_ordinal,
                    identifier_key = CASE WHEN role = 'holder' THEN @holderKey ELSE identifier_key END
                WHERE batch_id = @BatchId
                """, new { other.BatchId, holderKey });
            await ProjectAsync(projection, other, otherPublisher);
            Assert.Equal([otherPublisher], await PublishersAsync());

            var document = new SourceDocument("register", "DINUM", "Annuaire", siren,
                $"https://recherche-entreprises.api.gouv.fr/search?q={siren}", "Unité légale",
                JanuaryRelease.ToString("O"), null, "search.json", "Licence Ouverte", new string('b', 64));
            await using (var tx = await db.BeginTransactionAsync())
            {
                var unit = await LegalUnitObservation.AcceptAsync(db, tx, new(siren, EntrepriseObservation.Found, document,
                    new(document, siren, "Atelier", null, null, "5710", "A", null, null, null)), default);
                await tx.CommitAsync();
                await ProjectAsync(projection, unit, EntrepriseConnector.Source);
            }

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var contract = Assert.Single(await ItemsAsync(contracts));
            var contractUrl = $"{contracts}/{contract.GetProperty("contractKey").GetString()}";
            var versionUrl = $"{contractUrl}/versions/{contract.GetProperty("versionKey").GetString()}";
            Assert.Equal(otherPublisher, contract.GetProperty("source").GetString());
            var evidence = Assert.Single(await ItemsAsync(versionUrl + "/evidence"));
            Assert.Single(await ItemsAsync(contractUrl));
            var party = Assert.Single(await ItemsAsync(versionUrl + "/parties"), item => item.GetProperty("role").GetString() == "holder");
            var modification = Assert.Single(await ItemsAsync(versionUrl + "/modifications"));
            var matched = Assert.Single(await ItemsAsync(bySiren));
            Assert.Equal(party.GetProperty("observationKey").GetString(), matched.GetProperty("matchedPartyKey").GetString());
            Assert.Single(await ItemsAsync(bySiret));
            Assert.Equal(party.GetProperty("sourceReference").GetString(), matched.GetProperty("matchedPartySourceReference").GetString());
            Assert.Equal(party.GetProperty("observationKey").GetString(),
                Assert.Single(await ItemsAsync(contracts + "?role=holder")).GetProperty("matchedPartyKey").GetString());
            var canonicalHit = Assert.Single(await ItemsAsync($"/api/canonical/search?mode=public-contracts&q={siren}"));
            Assert.Equal(party.GetProperty("sourceReference").GetString(),
                canonicalHit.GetProperty("matchedFacts")[0].GetProperty("sourceReference").GetString());
            Assert.Single(await ItemsAsync($"/api/canonical/entities/{canonicalHit.GetProperty("id").GetGuid()}/contracts"));
            var legacyHit = Assert.Single(await ItemsAsync($"/api/search?q={siren}&source={otherPublisher}"));
            Assert.Equal(holderKey, legacyHit.GetProperty("id").GetString());
            Assert.Equal(party.GetProperty("sourceReference").GetString(),
                legacyHit.GetProperty("sources")[0].GetProperty("sourceReference").GetString());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(legacy)).StatusCode);
            Assert.Single(await ItemsAsync(legacy + "/contracts"));
            foreach (var proof in new[] { evidence, party, modification })
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(ProofUrl(proof))).StatusCode);

            var decp = await AcceptEditionAsync(store, "2026-01", JanuaryRelease, 'a', market);
            await ProjectAsync(projection, decp);
            Assert.Equal([DecpConnector.Source, otherPublisher], await PublishersAsync());
            var decpEvidence = Assert.Single(await ItemsAsync(versionUrl + "/evidence"),
                item => item.GetProperty("source").GetString() == DecpConnector.Source);
            var correction = await AcceptEditionAsync(store, "2026-01", JanuaryRelease.AddDays(1), 'c', ("market-1", 'b', 120m));
            await ProjectAsync(projection, correction);
            Assert.Equal(otherPublisher, Assert.Single(await ItemsAsync(versionUrl + "/evidence")).GetProperty("source").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(ProofUrl(decpEvidence))).StatusCode);

            await store.WithdrawAsync(DecpConnector.Source, "observation", buyerKey, default);
            Assert.Equal([otherPublisher], await PublishersAsync());
            Assert.Equal(otherPublisher, Assert.Single(await ItemsAsync(contracts)).GetProperty("source").GetString());
            Assert.Single(await ItemsAsync(contractUrl));
            foreach (var proof in new[] { evidence, party, modification })
                Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(ProofUrl(proof))).StatusCode);
            Assert.Empty(await ItemsAsync($"/api/search?q={siren}&source={DecpConnector.Source}"));

            await store.WithdrawAsync(otherPublisher, "observation", party.GetProperty("observationKey").GetString()!, default);
            Assert.Empty(await PublishersAsync());
            Assert.Empty(await ItemsAsync(bySiren));
            Assert.Single(await ItemsAsync(contracts));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(ProofUrl(party))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(ProofUrl(evidence))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(ProofUrl(modification))).StatusCode);

            await store.WithdrawAsync(otherPublisher, "observation", buyerKey, default);
            Assert.Empty(await PublishersAsync());
            Assert.Empty(await ItemsAsync(contracts));
            Assert.Empty(await ItemsAsync(bySiren));
            Assert.Empty(await ItemsAsync($"/api/canonical/search?mode=public-contracts&q={siren}"));
            Assert.Empty(await ItemsAsync($"/api/search?q={siren}&source={otherPublisher}"));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(contractUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(legacy)).StatusCode);
            foreach (var proof in new[] { evidence, party, modification })
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(ProofUrl(proof))).StatusCode);

            async Task<JsonElement[]> ItemsAsync(string url) =>
                (await http.GetFromJsonAsync<JsonElement>(url)).GetProperty("items").EnumerateArray().ToArray();
            static string ProofUrl(JsonElement item) => "/api/canonical/sources/" + item.GetProperty("sourceReference").GetString();
            Task<IEnumerable<string>> PublishersAsync() => db.QueryAsync<string>("""
                SELECT source FROM knowledge.contract_contribution
                WHERE siren = @siren AND can_request AND can_publish AND can_review_rne
                ORDER BY source
                """, new { siren });
        });

    [PostgreSqlFact]
    public Task RestrictedBuyerLosesItsMarketsAndTheHoldersLeaseButKeepsItsOwnRenewal() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string buyer = "732829320";
            const string holder = "552100554";
            var projection = new IdentityProjection(dataSource);
            await ProjectAsync(projection, await AcceptEditionAsync(new SnapshotStore(dataSource),
                "2026-01", JanuaryRelease, 'a', ("market-1", 'a', 100m)));
            var queue = new EnrichmentQueue(dataSource);
            Assert.NotNull(await queue.ClaimAsync(EntrepriseConnector.Source, default, holder, requireAdmission: true, archivedOnly: false));

            var proof = new SourceDocument("restriction", "DINUM", "Annuaire", buyer,
                $"https://recherche-entreprises.api.gouv.fr/search?q={buyer}", "Contrôle de diffusion",
                JanuaryRelease.ToString("O"), null, "search.json", "Licence Ouverte", new string('b', 64));
            await using var tx = await db.BeginTransactionAsync();
            var restricted = await LegalUnitObservation.AcceptAsync(db, tx,
                new(buyer, EntrepriseObservation.Restricted, proof), default);
            await tx.CommitAsync();
            await projection.ProjectAsync(ObservationBatchAccepted.Create(
                restricted.BatchId!.Value, EntrepriseConnector.Source, restricted.Revision), default);

            Assert.Empty(await db.QueryAsync<long>("SELECT observation_id FROM read_model.public_contract_evidence"));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT outcome = 'withdrawn' AND lease_token IS NULL AND next_attempt_at IS NULL
                FROM knowledge.enrichment_request WHERE kind = 'entreprises' AND request_key = @holder
                """, new { holder }));
            Assert.NotNull(await queue.ClaimAsync(EntrepriseConnector.Source, default, buyer, requireAdmission: true, archivedOnly: false));
            Assert.Equal(buyer, await db.QuerySingleAsync<string>(
                "SELECT siren FROM knowledge.directory_sponsor WHERE source = 'decp'"));
        });

    private static Task<SnapshotResult> AcceptEditionAsync(SnapshotStore store, string period, DateTimeOffset releasedAt,
        char archiveHash, params (string MarketId, char Version, decimal Amount)[] markets) =>
        AcceptEditionFromAsync(store, DecpConnector.Source, period, releasedAt, archiveHash, markets);

    private static async Task<SnapshotResult> AcceptEditionFromAsync(SnapshotStore store, string publisher, string period,
        DateTimeOffset releasedAt, char archiveHash, params (string MarketId, char Version, decimal Amount)[] markets)
    {
        var filename = $"decp-{period}.json";
        var sha256 = new string(archiveHash, 64);
        var timestamp = releasedAt.ToString("O", CultureInfo.InvariantCulture);
        var resourceId = Guid.NewGuid().ToString("D");
        var url = "https://static.data.gouv.fr/resources/donnees-essentielles-de-la-commande-publique-fichiers-consolides/"
            + $"{releasedAt:yyyyMMdd-HHmmss}/{filename}";
        var source = new SourceDocument($"decp:{resourceId}:{sha256}", "Ministères économiques et financiers",
            "Données essentielles de la commande publique - fichiers consolidés", resourceId, url,
            filename, timestamp, timestamp, filename, "Licence Ouverte / Open Licence", sha256);
        var document = new ObservationDocument($"archive:decp:{period}", $"{resourceId}:{timestamp}:{sha256}", source.Producer, source.Title,
            source.Url, source.License, releasedAt, null, sha256, releasedAt);
        var records = markets.Select((market, index) =>
        {
            var locator = period == "2022" ? $"$.marches[{index}]" : $"$.marches.marche[{index}]";
            var modification = $"{locator}.modifications[0].modification";
            return new DecpRecord(source, locator, market.MarketId, "73282932000074", true, new string(market.Version, 64),
                null, null, null, null, null, null, null, market.Amount, null, [],
                [new(1, null, null, 20m, null, [new("SIREN", "552100554", true, $"{modification}.titulaires[0].titulaire")], modification)]);
        });
        await using var cursor = records.ToAsyncEnumerable().GetAsyncEnumerator();
        Assert.True(await cursor.MoveNextAsync());
        return await store.AcceptAsync(new(publisher, document, [], 0, 0, new Dictionary<string, int>()),
            default, scope: period, contracts: new PublicContracts(cursor, () => (markets.Length, 0)));
    }

    private static Task ProjectAsync(IdentityProjection projection, SnapshotResult accepted, string publisher = DecpConnector.Source)
    {
        Assert.Equal("accepted", accepted.Outcome);
        return projection.ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, publisher, accepted.Revision), default);
    }
}
