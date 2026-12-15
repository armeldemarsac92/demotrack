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
    public Task MonthlyCorrectionKeepsEvidenceFromOtherMonthsAndWithdrawalRemovesOnlyTheTargetedModification() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var original = ("market-1", 'a', 100m);
            var january = await AcceptEditionAsync(store, "2026-01", JanuaryRelease, 'a', original);
            Assert.Empty(await ReadEvidenceAsync());
            await ProjectAsync(projection, january);

            var february = await AcceptEditionAsync(store, "2026-02", JanuaryRelease.AddMonths(1), 'b', original);
            await ProjectAsync(projection, february);
            var februaryBatch = february.BatchId!.Value;
            Assert.Equal([(january.BatchId!.Value, 100m), (februaryBatch, 100m)], await ReadEvidenceAsync());

            var corrected = await AcceptEditionAsync(store, "2026-01", JanuaryRelease.AddMonths(1).AddDays(1), 'c',
                ("market-1", 'b', 120m));
            await ProjectAsync(projection, corrected);
            var correctedBatch = corrected.BatchId!.Value;
            (Guid, decimal)[] expected = [(februaryBatch, 100m), (correctedBatch, 120m)];
            Assert.Equal(expected, await ReadEvidenceAsync());

            var modificationKey = await db.QuerySingleAsync<string>("""
                SELECT modification.modification_key
                FROM read_model.public_contract_modification AS modification
                JOIN read_model.public_contract_evidence AS evidence USING (observation_id)
                WHERE evidence.batch_id = @februaryBatch
                """, new { februaryBatch });
            await store.WithdrawAsync(DecpConnector.Source, "observation", modificationKey, default);

            Assert.Equal(expected, await ReadEvidenceAsync());
            Assert.Equal(correctedBatch, await db.QuerySingleAsync<Guid>("""
                SELECT evidence.batch_id
                FROM read_model.public_contract_modification
                JOIN read_model.public_contract_evidence AS evidence USING (observation_id)
                """));
            Assert.Equal(correctedBatch, await db.QuerySingleAsync<Guid>("""
                SELECT batch_id FROM read_model.public_contract_party WHERE modification_key IS NOT NULL
                """));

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

    private static async Task<SnapshotResult> AcceptEditionAsync(SnapshotStore store, string period, DateTimeOffset releasedAt,
        char archiveHash, params (string MarketId, char Version, decimal Amount)[] markets)
    {
        var filename = $"decp-{period}.json";
        var sha256 = new string(archiveHash, 64);
        var timestamp = releasedAt.ToString("O", CultureInfo.InvariantCulture);
        var source = new SourceDocument(filename, "DECP", "Marchés publics", filename, $"https://example.test/{filename}",
            filename, timestamp, timestamp, filename, "Licence Ouverte", sha256);
        var document = new ObservationDocument($"archive:decp:{period}", sha256, source.Producer, source.Title,
            source.Url, source.License, releasedAt, null, sha256, releasedAt);
        var records = markets.Select((market, index) =>
        {
            var locator = $"$.marches.marche[{index}]";
            var modification = $"{locator}.modifications[0].modification";
            return new DecpRecord(source, locator, market.MarketId, "73282932000074", true, new string(market.Version, 64),
                null, null, null, null, null, null, null, market.Amount, null, [],
                [new(1, null, null, 20m, null, [new("SIREN", "552100554", true, $"{modification}.titulaires[0].titulaire")], modification)]);
        });
        await using var cursor = records.ToAsyncEnumerable().GetAsyncEnumerator();
        Assert.True(await cursor.MoveNextAsync());
        return await store.AcceptAsync(new(DecpConnector.Source, document, [], 0, 0, new Dictionary<string, int>()),
            default, scope: period, contracts: new PublicContracts(cursor, () => (markets.Length, 0)));
    }

    private static Task ProjectAsync(IdentityProjection projection, SnapshotResult accepted)
    {
        Assert.Equal("accepted", accepted.Outcome);
        return projection.ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, DecpConnector.Source, accepted.Revision), default);
    }
}
