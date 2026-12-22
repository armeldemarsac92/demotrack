using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class AssociationAccountObservationsTests
{
    private const string First = "000000018_31122024";
    private const string Second = "000000026_31122023";
    private const string FirstRecord = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private const string FirstResponse = """
        {"total_count":1,"records":[
          {"record":{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","fields":{
            "id":"000000018_31122024","source":"dca","titre":"Association fictive des Nuages",
            "dca_siren":"000000018","dca_datecloture":"2024-12-31T00:00:00+00:00",
            "dca_rectificatif_version":0,"dateparution":"2025-03-15"}}}
        ]}
        """;
    private const string SecondResponse = """
        {"total_count":1,"records":[
          {"record":{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","fields":{
            "id":"000000026_31122023","source":"dca","titre":"Association fictive des Étoiles",
            "dca_siren":"000000026","dca_datecloture":"2023-12-31",
            "dca_rectificatif_version":1,"dateparution":"2024-06-21"}}}
        ]}
        """;

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["AssociationAccounts:Deposits:0"] = Second,
        ["AssociationAccounts:Deposits:1"] = First
    }).Build();

    private static OrganizationFiling Read(string response, string reference, DateTimeOffset collectedAt) =>
        AssociationAccountObservations.ReadJson(Encoding.UTF8.GetBytes(response), AssociationAccountReference.Parse(reference)!, collectedAt);

    [Fact]
    public void EachDepositProducesAnOriginalLegalUnitAttestationWithItsOwnProof()
    {
        var selection = AssociationAccountObservations.Selection(Config());
        Assert.Equal([First, Second], selection.Select(item => item.Id));
        var collectedAt = DateTimeOffset.UtcNow;
        var firstReading = Read(FirstResponse, First, collectedAt);
        var secondReading = Read(SecondResponse, Second, collectedAt);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FirstResponse))), firstReading.Document.Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SecondResponse))), secondReading.Document.Sha256);
        Assert.Equal(AssociationAccountDeposit.Producer, firstReading.Document.Producer);
        Assert.Contains(Uri.EscapeDataString($"id = '{First}'"), firstReading.Document.Url);
        Assert.DoesNotContain(Second, firstReading.Document.Url);
        Assert.Contains(Uri.EscapeDataString($"id = '{Second}'"), secondReading.Document.Url);
        Assert.DoesNotContain(First, secondReading.Document.Url);
        Assert.Equal(0, firstReading.Revision);
        Assert.Equal(1, secondReading.Revision);
        Assert.Equal(new FilingClosure(new DateOnly(2024, 12, 31), "day", "2024-12-31T00:00:00+00:00",
            "$.records[0].record.fields.dca_datecloture"), firstReading.Closure);
        Assert.Equal(new FilingClosure(new DateOnly(2023, 12, 31), "day", "2023-12-31",
            "$.records[0].record.fields.dca_datecloture"), secondReading.Closure);
        Assert.Null(firstReading.DepositType);
        Assert.Null(secondReading.DepositType);

        var first = firstReading.Observation;
        Assert.Equal("Association fictive des Nuages", first.DisplayName);
        Assert.Equal("legal_unit", first.OrganizationKind);
        Assert.Equal(["siren:000000018"], first.RegistryIdentifiers);
        Assert.Equal(SirenEvidence.Attestation, first.SirenEvidence);
        Assert.Equal(new AttestationOrigin("declarant:siren:000000018", First, true), first.IdentifierOrigin);
        Assert.Equal("official_record", first.Evidence.AssertionKind);
        Assert.Equal(new DateOnly(2025, 3, 15), first.Evidence.ObservedOn);
        Assert.Contains("2024-12-31", first.Evidence.Locator);
        Assert.NotEqual(first.Evidence.ExternalId, first.SourceEntityId);
        Assert.Equal(First, first.Evidence.SourceRecordId);
        Assert.Contains(First, first.Evidence.DocumentAliases!);
        Assert.Equal(First, first.Evidence.CarryWithdrawal);
        Assert.Equal([AssociationAccountDeposit.DilaRecords + "/" + FirstRecord], first.Evidence.References);
        Assert.Contains("$.records[0].record.fields", first.Evidence.Locator);
        Assert.Contains("$.records[0].record.fields", secondReading.Observation.Evidence.Locator);
    }

    [Fact]
    public void InvalidOrIncompleteRecordInvalidatesTheEntireSelection()
    {
        var mismatched = FirstResponse.Replace("\"dca_siren\":\"000000018\"", "\"dca_siren\":\"000000026\"", StringComparison.Ordinal);
        var error = Assert.Throws<InvalidDataException>(() => Read(mismatched, First, DateTimeOffset.UtcNow));
        Assert.Contains("invalide", error.Message);

        var incomplete = FirstResponse.Replace("\"total_count\":1", "\"total_count\":2", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => Read(incomplete, First, DateTimeOffset.UtcNow));
    }

    [PostgreSqlFact]
    public Task AnIndependentReceiptAndTheRetryDeadlineSurviveRestart() => WithDatabase(async (dataSource, db) =>
    {
        const string source = AssociationAccountObservations.Source;
        var clock = new CollectionClock();
        var config = Config();
        var projection = new IdentityProjection(dataSource);
        using var first = new FilingResponses(FirstResponse, HttpStatusCode.TooManyRequests);
        var error = await Assert.ThrowsAsync<PublicationRateLimitedException>(() => first.ImportAsync(dataSource, config, source, clock));
        Assert.Equal(clock.Now.AddHours(1), error.BlockedUntil);
        Assert.Equal(First, await db.QuerySingleAsync<string>("SELECT record_key FROM ingestion.filing_edition"));
        await FilingResponses.DeliverAsync(projection, db, source);
        Assert.Equal(First, await db.QuerySingleAsync<string>("SELECT record_key FROM knowledge.current_filing"));

        using var retry = new FilingResponses(SecondResponse);
        await Assert.ThrowsAsync<PublicationRateLimitedException>(() => retry.ImportAsync(dataSource, config, source, clock));
        Assert.Empty(retry.Requests);
        clock.Now = error.BlockedUntil;
        Assert.Equal("accepted", (await retry.ImportAsync(dataSource, config, source, clock))?.Outcome);
        Assert.Contains(Second, Assert.Single(retry.Requests));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.outbox"));

        await FilingResponses.DeliverAsync(projection, db, source);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));

        // A later correction can also contest a notice held by an older receipt.
        var conflict = SecondResponse.Replace(new string('b', 40), FirstRecord.ToUpperInvariant(), StringComparison.Ordinal)
            .Replace("version\":1", "version\":2", StringComparison.Ordinal);
        await HistoricalFilings.AcceptAsync(dataSource, source, [Read(conflict, Second, clock.Now)], default);
        await FilingResponses.DeliverAsync(projection, db, source);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));
    });

    [PostgreSqlFact]
    public Task CompetingDepositsLoseTheirAttributionsWhenFirstArrivesFirst() =>
        CompetingDeposits(secondFirst: false, withdrawFirst: false);

    [PostgreSqlFact]
    public Task CompetingDepositsLoseTheirAttributionsWhenSecondArrivesFirst() =>
        CompetingDeposits(secondFirst: true, withdrawFirst: false);

    [PostgreSqlFact]
    public Task AWithheldDepositCannotTransferItsNoticeWhenItArrivesFirst() =>
        CompetingDeposits(secondFirst: false, withdrawFirst: true);

    [PostgreSqlFact]
    public Task AWithheldDepositCannotTransferItsNoticeWhenItArrivesSecond() =>
        CompetingDeposits(secondFirst: true, withdrawFirst: true);

    private static Task CompetingDeposits(bool secondFirst, bool withdrawFirst) => WithDatabase(async (dataSource, db) =>
    {
        const string source = AssociationAccountObservations.Source;
        const string third = "000000034_31122024";
        var time = DateTimeOffset.UtcNow;
        var duplicate = SecondResponse.Replace(new string('b', 40), FirstRecord.ToUpperInvariant(), StringComparison.Ordinal);
        var first = Read(FirstResponse, First, time);
        var second = Read(duplicate, Second, time);
        var independent = Read(FirstResponse.Replace("000000018", "000000034", StringComparison.Ordinal)
            .Replace(FirstRecord, new string('c', 40), StringComparison.Ordinal)
            .Replace("Nuages", "Lunes", StringComparison.Ordinal), third, time);
        Assert.Equal(first.UniqueNotice, second.UniqueNotice, ignoreCase: true);

        var projection = new IdentityProjection(dataSource);
        if (withdrawFirst)
            await new SnapshotStore(dataSource).WithdrawAsync(source, "document", First, default);

        Task<SnapshotResult> Accept(params OrganizationFiling[] readings) =>
            HistoricalFilings.AcceptAsync(dataSource, source, readings, default);
        Task Deliver() => FilingResponses.DeliverAsync(projection, db, source);
        static string? Proof(OrganizationFiling filing, SnapshotResult result) =>
            CanonicalReads.Reference("organization", source, result.Revision, filing.Observation.Evidence.ExternalId);

        var independentProof = Proof(independent, await Accept(independent));
        var earlier = secondFirst ? second : first;
        var later = secondFirst ? first : second;
        var earlierProof = Proof(earlier, await Accept(earlier));
        await Deliver();

        await using var app = await StartApiAsync(dataSource);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (!withdrawFirst || secondFirst)
            await AssertPublishedProofAsync(http, earlierProof, earlier.Document.Sha256, earlier.Observation.Evidence.Locator);

        var laterProof = Proof(later, await Accept(later));
        async Task AssertCompetition()
        {
            Assert.Equal([First, Second, third], await db.QueryAsync<string>("""
                SELECT record_key FROM ingestion.filing_edition WHERE source = @source ORDER BY record_key
                """, new { source }));
            Assert.Equal(third, await db.QuerySingleAsync<string>("""
                SELECT record_key FROM knowledge.current_filing WHERE source = @source
                """, new { source }));
            Assert.Equal("000000034", await db.QuerySingleAsync<string>("""
                SELECT siren FROM knowledge.direct_organization_siren WHERE source = @source
                """, new { source }));
            foreach (var proof in new[] { earlierProof, laterProof })
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + proof)).StatusCode);
            await AssertPublishedProofAsync(http, independentProof, independent.Document.Sha256, independent.Observation.Evidence.Locator);
        }

        await AssertCompetition();
        await Deliver();
        await AssertCompetition();
        await Accept(later, earlier, independent);
        await Deliver();
        Assert.True(await projection.RebuildAsync(source, default));
        await AssertCompetition();
        if (withdrawFirst)
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM ingestion.document WHERE source = @source AND external_id = @First
                """, new { source, First }));
    });

    private sealed class CollectionClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [PostgreSqlFact]
    public Task CorrectionReplayAndWithdrawalPreserveIndependentDepositProofs() => WithDatabase(async (dataSource, db) =>
    {
        var source = AssociationAccountObservations.Source;
        var projection = new IdentityProjection(dataSource);
        var time = DateTimeOffset.UtcNow;
        var first = Read(FirstResponse, First, time);
        var second = Read(SecondResponse, Second, time);
        var corrected = Read(FirstResponse.Replace("\"dca_rectificatif_version\":0", "\"dca_rectificatif_version\":1",
                StringComparison.Ordinal).Replace("Nuages", "Ciels", StringComparison.Ordinal), First, time.AddMinutes(1));

        long projected = 0;
        async Task<SnapshotResult> Publish(params OrganizationFiling[] readings)
        {
            var result = await HistoricalFilings.AcceptAsync(dataSource, source, readings, default);
            Assert.Equal("accepted", result.Outcome);
            var batches = await db.QueryAsync<(Guid Id, long Revision)>("""
                SELECT id, revision FROM ingestion.batch WHERE source = @source AND revision > @projected ORDER BY revision DESC
                """, new { source, projected });
            foreach (var batch in batches)
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.Id, source, batch.Revision), default);
            projected = result.Revision;
            return result;
        }

        await Publish(first, second);
        var current = await Publish(corrected, second);
        var replay = await HistoricalFilings.AcceptAsync(dataSource, source,
            [first with { Document = first.Document with { CollectedAt = time.AddMinutes(2) } }, second], default);
        Assert.Equal("preserved-current-edition", replay.Outcome);
        Assert.Equal(current.Revision, replay.Revision);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.document WHERE source = @source AND external_id IN (@First, @Second)
            """, new { source, First, Second }));

        // A deposit omitted from the selection still cannot be reintroduced at an older native version.
        var omitted = await HistoricalFilings.AcceptAsync(dataSource, source, [second], default);
        Assert.Equal("unchanged", omitted.Outcome);
        Assert.Equal(current.Revision, omitted.Revision);
        Assert.Equal(corrected.Document.Sha256, await db.QuerySingleOrDefaultAsync<string>("""
            SELECT doc.sha256 FROM knowledge.direct_organization_siren claim
            JOIN ingestion.document doc ON doc.id = claim.document_id
            WHERE claim.source = @source AND claim.siren = '000000018'
            """, new { source }));
        Assert.Equal("preserved-current-edition",
            (await HistoricalFilings.AcceptAsync(dataSource, source, [first, second], default)).Outcome);
        Assert.True(await projection.RebuildAsync(source, default));

        var attachments = (await db.QueryAsync<(string Siren, string Url, string Sha256)>("""
            SELECT claim.siren, doc.url, doc.sha256 FROM knowledge.direct_organization_siren claim
            JOIN ingestion.document doc ON doc.id = claim.document_id
            WHERE claim.source = @source ORDER BY claim.siren
            """, new { source })).ToArray();
        Assert.Equal([("000000018", corrected.Document.Url, corrected.Document.Sha256),
            ("000000026", second.Document.Url, second.Document.Sha256)], attachments);

        // A legacy receipt whose source is withdrawn cannot acquire a typed closure on replay.
        await db.ExecuteAsync("""
            UPDATE ingestion.filing_edition
            SET closing_date = NULL, closing_precision = NULL, closing_raw = NULL, closing_locator = NULL
            WHERE source = @source AND record_key = @First AND active
            """, new { source, First });
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", First, default);
        Assert.Equal("000000026", await db.QuerySingleAsync<string>("""
            SELECT siren FROM knowledge.direct_organization_siren WHERE source = @source
            """, new { source }));
        Assert.Equal("unchanged", (await HistoricalFilings.AcceptAsync(dataSource, source, [corrected, second], default)).Outcome);
        Assert.Null(await db.QuerySingleAsync<DateOnly?>("""
            SELECT closing_date FROM ingestion.filing_edition
            WHERE source = @source AND record_key = @First AND active
            """, new { source, First }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.direct_organization_siren
            WHERE source = @source AND siren = '000000018'
            """, new { source }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.direct_organization_siren
            WHERE source = @source AND siren = '000000026'
            """, new { source }));
    });

    [Fact]
    public void ScheduledOnlyIfExplicitlyEnabledWithSelection()
    {
        var config = Config();
        var adapter = SourceCatalog.Get(AssociationAccountObservations.Source);
        Assert.Equal(TimeSpan.FromDays(7), adapter.Interval);
        Assert.True(SourceCatalog.SupportsImport(AssociationAccountObservations.Source));
        Assert.False(adapter.IsEnabled(config));
        config["Sync:Sources:jo-associations"] = "true";
        Assert.True(adapter.IsEnabled(config));
        config["AssociationAccounts:Deposits:0"] = "000000018_31122023";
        Assert.Equal(2, AssociationAccountObservations.Selection(config).Length);
        config["AssociationAccounts:Deposits:0"] = First;
        Assert.Throws<InvalidDataException>(() => AssociationAccountObservations.Selection(config));
        var empty = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sync:Sources:jo-associations"] = "true"
        }).Build();
        Assert.False(adapter.IsEnabled(empty));
    }
}
