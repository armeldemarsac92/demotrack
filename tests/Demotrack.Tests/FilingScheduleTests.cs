using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class FilingScheduleTests
{
    [PostgreSqlFact]
    public Task CollectionUsesTheOldestSelectedConfirmationAndHonorsProviderRetryAfter() => WithDatabase(async (dataSource, _) =>
    {
        const string jo = AssociationAccountObservations.Source;
        const string bodacc = BodaccAccountObservations.Source;
        const string first = "000000018_31122024";
        const string second = "000000026_31122023";
        const string unselected = "000000018_31122023";
        const string missing = "000000026_31122024";
        var now = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new CollectionClock { Now = now };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Sync:Sources:{jo}"] = "true",
            [$"Sync:Sources:{bodacc}"] = "true",
            [$"{AssociationAccountObservations.DepositsKey}:0"] = first,
            [$"{AssociationAccountObservations.DepositsKey}:1"] = second,
            [$"{BodaccAccountObservations.DepositsKey}:0"] = "C20250054524"
        }).Build();
        using var provider = new LimitedProvider(clock);
        var registrations = new ServiceCollection().AddLogging().AddSingleton(dataSource)
            .AddSingleton<TimeProvider>(clock).AddSingleton<IConfiguration>(configuration).AddSingleton<JournalRecovery>();
        CanonicalHost.RegisterImports(registrations, [jo, bodacc]);
        registrations.AddSingleton<IHttpClientFactory>(provider);
        await using var services = registrations.BuildServiceProvider();

        await HistoricalFilings.AcceptAsync(dataSource, jo,
            [Filing(first, 'a', now.AddDays(-2)), Filing(second, 'b', now.AddDays(-1)), Filing(unselected, 'c', now.AddDays(-20))], default);

        Assert.Equal(TimeSpan.FromDays(5), await RunAfterRestartAsync(jo));
        Assert.Equal(0, provider.Requests);

        clock.Now += TimeSpan.FromDays(5);
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(jo));
        Assert.Equal(1, provider.Requests);

        // Restart and change the selection while the same provider is blocked.
        clock.Now += TimeSpan.FromMinutes(10);
        configuration[$"{AssociationAccountObservations.DepositsKey}:1"] = missing;
        Assert.Equal(TimeSpan.FromMinutes(50), await RunAfterRestartAsync(jo));
        Assert.Equal(1, provider.Requests);
        clock.Now += TimeSpan.FromMinutes(50);
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(jo));
        Assert.Equal(2, provider.Requests);
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(bodacc));
        Assert.Equal(3, provider.Requests);

        // Mandates and filings have independent identities but use the
        // same record service. Verify both directions across a restart.
        using var shared = new HttpClient(new PublicationCooldown(dataSource, clock) { InnerHandler = provider });
        await Assert.ThrowsAsync<PublicationRateLimitedException>(() =>
            shared.GetAsync(BodaccAccountDeposit.Records + "?where=mandate"));
        Assert.Equal(3, provider.Requests);
        clock.Now += TimeSpan.FromHours(1);
        using var limited = await shared.GetAsync(BodaccAccountDeposit.Records + "?where=mandate");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(4, provider.Requests);
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(TimeSpan.FromMinutes(55), await RunAfterRestartAsync(bodacc));
        Assert.Equal(4, provider.Requests);
        Assert.Equal(BodaccMandates.Source, SourceCatalog.PublicationProvider(new Uri(BodaccAccountDeposit.Records)));

        async Task<TimeSpan> RunAfterRestartAsync(string source)
        {
            var schedule = Assert.Single(CanonicalWorker.EnabledSchedules(configuration), item => item.Source == source);
            using var worker = new CanonicalWorker.SnapshotCollection([schedule], services, dataSource, clock,
                NullLogger<CanonicalWorker.SnapshotCollection>.Instance);
            return await worker.RunOnceAsync(schedule, default);
        }
    });

    [PostgreSqlFact]
    public Task ARevisionConflictDoesNotBlockALaterKeyOrReplaceItsPreviousProof() => WithDatabase(async (dataSource, db) =>
    {
        const string source = "public-ledger";
        const string good = "000000018-2025";
        const string conflict = "000000026-2025";
        var interval = TimeSpan.FromDays(7);
        var clock = new CollectionClock { Now = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero) };
        await using var services = new ServiceCollection().AddSingleton(dataSource).AddSingleton<TimeProvider>(clock)
            .BuildServiceProvider();
        var projection = new IdentityProjection(dataSource);
        var previous = Filing(conflict, 'b', clock.Now - interval);
        await HistoricalFilings.AcceptAsync(dataSource, source, [previous], default);
        await FilingResponses.DeliverAsync(projection, db, source);

        var valid = Filing(good, 'a', clock.Now);
        var reader = new Ledger(Filing(conflict, 'c', clock.Now), valid);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FilingSchedule.CollectAsync(services, source, reader, interval, clock.Now, default));
        Assert.Equal([conflict, good], reader.Requests);
        Assert.Equal(conflict, await db.QuerySingleAsync<string>("SELECT record_key FROM ingestion.pending_filing"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.outbox"));
        await FilingResponses.DeliverAsync(projection, db, source);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));

        var resumed = new Ledger(valid, previous with { Document = previous.Document with { CollectedAt = clock.Now } });
        var next = await FilingSchedule.CollectAsync(services, source, resumed, interval, clock.Now, default);
        Assert.Equal("unchanged", next.Result?.Outcome);
        Assert.Equal(conflict, Assert.Single(resumed.Requests));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.pending_filing"));
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", good, default);
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Equal(previous.Document.Sha256, await db.QuerySingleAsync<string>("""
            SELECT d.sha256 FROM knowledge.current_filing f JOIN ingestion.document d ON d.id = f.document_id
            """));
    });

    [PostgreSqlFact]
    public Task ACorrectionSettlesTheNoticeWithoutReplayingTheOtherReceipt() => WithDatabase(async (dataSource, db) =>
    {
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(TimeProvider.System).BuildServiceProvider();
        var projection = new IdentityProjection(dataSource);
        const string first = "bulletin-a", second = "bulletin-b";
        const string left = "000000018-2025", right = "000000026-2025";
        const string notice = "https://registre.test/avis-1";
        var now = DateTimeOffset.UtcNow;
        var a = Filing(left, 'a', now, notice);
        var b = Filing(right, 'b', now, notice);
        var correction = Filing(right, 'c', now, "https://registre.test/avis-2", revision: 1);

        async Task Collect(string source, OrganizationFiling edition)
        {
            await FilingSchedule.CollectAsync(services, source, new Ledger(edition), TimeSpan.FromDays(1), null, default);
            await FilingResponses.DeliverAsync(projection, db, source);
        }

        Task<IEnumerable<string>> Visible() => db.QueryAsync<string>(
            "SELECT record_key FROM knowledge.current_filing ORDER BY record_key");

        await Collect(first, a);
        Assert.Equal([left], await Visible());
        await Collect(second, b);
        Assert.Empty(await Visible());
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request
            WHERE kind = 'entreprises' AND outcome IS DISTINCT FROM 'withdrawn'
            """));

        await Collect(second, correction);
        Assert.Equal([left, right], await Visible());
        await Collect(second, b);
        Assert.True(await projection.RebuildAsync(first, default));
        Assert.Equal([left, right], await Visible());
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.filing_notice_transition"));
        Assert.Equal(["000000018", "000000026"], await db.QueryAsync<string>("""
            SELECT request_key FROM knowledge.enrichment_request
            WHERE kind = 'entreprises' AND outcome IS DISTINCT FROM 'withdrawn' ORDER BY request_key
            """));
    });

    [PostgreSqlFact]
    public Task ConcordantReadersKeepTheFilingWhenBulletinAArrivesFirst() =>
        ConcordantReadersKeepTheFiling("bulletin-a", "bulletin-b");

    [PostgreSqlFact]
    public Task ConcordantReadersKeepTheFilingWhenBulletinBArrivesFirst() =>
        ConcordantReadersKeepTheFiling("bulletin-b", "bulletin-a");

    private static Task ConcordantReadersKeepTheFiling(string first, string second) => WithDatabase(async (dataSource, db) =>
    {
        const string key = "000000018-2025", notice = "https://registre.test/avis-1";
        var filing = Filing(key, 'a', DateTimeOffset.UtcNow, notice);
        var projection = new IdentityProjection(dataSource);
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(TimeProvider.System).BuildServiceProvider();

        async Task Collect(string source)
        {
            await FilingSchedule.CollectAsync(services, source, new Ledger(filing), TimeSpan.FromDays(1), null, default);
            await FilingResponses.DeliverAsync(projection, db, source);
        }

        Task<IEnumerable<string>> Requests() => db.QueryAsync<string>("""
            SELECT request_key FROM knowledge.enrichment_request
            WHERE kind = 'entreprises' AND outcome IS DISTINCT FROM 'withdrawn'
            """);

        async Task AssertKnown()
        {
            Assert.Equal([key], await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
            Assert.Equal(["000000018"], await Requests());
        }

        await Collect(first);
        await AssertKnown();
        await Collect(second);
        await AssertKnown();

        await Collect(second);
        await Collect(first);
        Assert.True(await projection.RebuildAsync(first, default));
        Assert.True(await projection.RebuildAsync(second, default));
        await AssertKnown();
        Assert.Equal(["bulletin-a", "bulletin-b"], await db.QueryAsync<string>("""
            SELECT source FROM ingestion.filing_edition WHERE record_key = @key ORDER BY source
            """, new { key }));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts"));
        Assert.Empty(await db.QueryAsync<long>("SELECT edition_id FROM knowledge.filing_notice_transition WHERE disputed"));

        var snapshots = new SnapshotStore(dataSource);
        await snapshots.WithdrawAsync(first, "document", key, default);
        await AssertKnown();
        Assert.True(await projection.RebuildAsync(second, default));
        Assert.Equal(second, await db.QuerySingleAsync<string>("SELECT source FROM knowledge.current_filing"));
        await AssertKnown();

        await snapshots.WithdrawAsync(second, "document", key, default);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.Empty(await Requests());
    });

    [PostgreSqlFact]
    public Task ACorrectionSupersedesVerifiedCopiesOfTheEarlierNotice() => WithDatabase(async (dataSource, db) =>
    {
        const string first = "bulletin-a", second = "bulletin-b";
        const string key = "000000018-2025", notice = "https://registre.test/avis-1";
        var now = DateTimeOffset.UtcNow;
        var earlier = Filing(key, 'a', now, notice);
        var correction = Filing(key, 'b', now, notice, revision: 1);
        var projection = new IdentityProjection(dataSource);

        async Task Deliver(string source, OrganizationFiling edition)
        {
            await HistoricalFilings.AcceptAsync(dataSource, source, [edition], default);
            await FilingResponses.DeliverAsync(projection, db, source);
        }

        Task<string> PublishedDigest() => db.QuerySingleAsync<string>("""
            SELECT doc.sha256 FROM knowledge.current_filing f JOIN ingestion.document doc ON doc.id = f.document_id
            """);

        const string third = "bulletin-c";
        await Deliver(third, earlier);
        await Deliver(second, earlier);
        await HistoricalFilings.AcceptAsync(dataSource, first, [earlier], default);
        Assert.Equal(earlier.Document.Sha256, await PublishedDigest());
        await FilingResponses.DeliverAsync(projection, db, first);
        await Deliver(first, correction);
        Assert.Equal(correction.Document.Sha256, await PublishedDigest());
        var snapshots = new SnapshotStore(dataSource);
        await snapshots.WithdrawAsync(third, "observation", earlier.Observation.Evidence.ExternalId, default);
        Assert.Equal(correction.Document.Sha256, await PublishedDigest());
        await Deliver(second, earlier);
        Assert.True(await projection.RebuildAsync(second, default));
        Assert.Equal(correction.Document.Sha256, await PublishedDigest());
        await snapshots.WithdrawAsync(first, "document", key, default);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        await Deliver(second, correction);
        Assert.Equal(correction.Document.Sha256, await PublishedDigest());
    });

    [PostgreSqlFact]
    public Task EqualFilingsWithoutACommonIdentifierOriginRemainDisputed() => WithDatabase(async (dataSource, db) =>
    {
        const string first = "bulletin-a", second = "bulletin-b";
        const string key = "000000018-2025", notice = "https://registre.test/avis-1";
        var filing = Filing(key, 'a', DateTimeOffset.UtcNow, notice);
        var ambiguous = filing with { Observation = filing.Observation with { IdentifierOrigin = null } };
        var projection = new IdentityProjection(dataSource);

        await HistoricalFilings.AcceptAsync(dataSource, first, [filing], default);
        await FilingResponses.DeliverAsync(projection, db, first);
        Assert.Equal(key, await db.QuerySingleAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        await HistoricalFilings.AcceptAsync(dataSource, second, [ambiguous], default);
        await FilingResponses.DeliverAsync(projection, db, second);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));

        Assert.True(await projection.RebuildAsync(first, default));
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.Equal([first, second], await db.QueryAsync<string>("""
            SELECT source FROM ingestion.filing_edition WHERE notice_disputed ORDER BY source
            """));
        Assert.Empty(await db.QueryAsync<string>("""
            SELECT request_key FROM knowledge.enrichment_request
            WHERE kind = 'entreprises' AND outcome IS DISTINCT FROM 'withdrawn'
            """));
    });

    [PostgreSqlFact]
    public Task AWithheldCorrectionCannotReleaseAPreviouslyClaimedNotice() => WithDatabase(async (dataSource, db) =>
    {
        const string source = "public-ledger", left = "000000018-2025", right = "000000026-2025";
        const string notice = "https://registre.test/avis-1";
        var now = DateTimeOffset.UtcNow;
        var a = Filing(left, 'a', now, notice);
        var b = Filing(right, 'b', now, notice);
        var correction = Filing(left, 'c', now, "https://registre.test/avis-2", revision: 1);
        var projection = new IdentityProjection(dataSource);

        await HistoricalFilings.AcceptAsync(dataSource, source, [a, b], default);
        await FilingResponses.DeliverAsync(projection, db, source);
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", left, default);
        await HistoricalFilings.AcceptAsync(dataSource, source, [correction], default);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
    });

    [PostgreSqlFact]
    public Task ALateClaimStillCountsWhenTheCurrentEditionOmitsTheReference() => WithDatabase(async (dataSource, db) =>
    {
        const string source = "public-ledger", left = "000000018-2025", right = "000000026-2025";
        const string notice = "https://registre.test/avis-1";
        var now = DateTimeOffset.UtcNow;
        var earlier = Filing(left, 'a', now, notice);
        var latest = Filing(left, 'c', now, revision: 1);
        var other = Filing(right, 'b', now, notice);
        var projection = new IdentityProjection(dataSource);

        await HistoricalFilings.AcceptAsync(dataSource, source, [latest, other], default);
        await FilingResponses.DeliverAsync(projection, db, source);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.current_filing"));

        await HistoricalFilings.AcceptAsync(dataSource, source, [earlier], default);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.True(await projection.RebuildAsync(source, default));
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));
    });

    [PostgreSqlFact]
    public Task AWithheldReceiptCanRecoverTheNoticeWithoutItsDocument() => WithDatabase(async (dataSource, db) =>
    {
        const string source = "public-ledger", left = "000000018-2025", right = "000000026-2025";
        const string notice = "https://registre.test/avis-1";
        var a = Filing(left, 'a', DateTimeOffset.UtcNow, notice);
        var b = Filing(right, 'b', DateTimeOffset.UtcNow, notice);
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", left, default);
        await HistoricalFilings.AcceptAsync(dataSource, source, [a with { UniqueNotice = null }, b], default);
        await FilingResponses.DeliverAsync(new IdentityProjection(dataSource), db, source);
        Assert.Equal(right, await db.QuerySingleAsync<string>("SELECT record_key FROM knowledge.current_filing"));

        await HistoricalFilings.AcceptAsync(dataSource, source, [a], default);
        Assert.Empty(await db.QueryAsync<string>("SELECT record_key FROM knowledge.current_filing"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
    });

    private sealed class Ledger(params OrganizationFiling[] records) : IFilingReader
    {
        public IReadOnlyList<string> SelectedKeys => records.Select(item => item.Document.ExternalId).ToArray();
        internal List<string> Requests { get; } = [];

        public Task<IReadOnlyList<OrganizationFiling>> ReadAsync(string key, CancellationToken token)
        {
            Requests.Add(key);
            return Task.FromResult<IReadOnlyList<OrganizationFiling>>([records.Single(r => r.Document.ExternalId == key)]);
        }
    }

    private static OrganizationFiling Filing(string key, char hash, DateTimeOffset collectedAt,
        string? notice = null, int revision = 0)
    {
        var document = new ObservationDocument(key, $"filing:{revision}", "Test",
            "Dépôt fictif", "https://example.test/" + key, "Licence Ouverte", collectedAt, null, new string(hash, 64));
        var observation = new OrganizationObservation(new("deposit:" + key, "Exercice", "official_record", null,
            notice is null ? [] : [notice],
            SourceRecordId: key), "declarant:" + key[..9], "Association fictive", "legal_unit", "unknown", null, [],
            ["siren:" + key[..9]], SirenEvidence: SirenEvidence.Attestation)
        { IdentifierOrigin = new("declarant:siren:" + key[..9], key, true) };
        return new(document, observation, revision) { UniqueNotice = notice };
    }

    private sealed class CollectionClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LimitedProvider(TimeProvider clock) : HttpMessageHandler, IHttpClientFactory
    {
        internal int Requests { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var bodacc = request.RequestUri!.Host.StartsWith("bodacc-", StringComparison.Ordinal);
            var response = new HttpResponseMessage(bodacc ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = bodacc
                ? new RetryConditionHeaderValue(TimeSpan.FromHours(1))
                : new RetryConditionHeaderValue(clock.GetUtcNow().AddHours(1));
            return Task.FromResult(response);
        }
    }
}
