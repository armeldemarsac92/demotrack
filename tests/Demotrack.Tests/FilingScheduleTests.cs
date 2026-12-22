using System.Net;
using System.Net.Http.Headers;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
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

        OrganizationFiling Filing(string key, char hash, int ageInDays)
        {
            var document = new ObservationDocument(key, AssociationAccountObservations.MappingVersion + ":0", "Test",
                "Dépôt fictif", "https://example.test/" + key, "Licence Ouverte", now.AddDays(-ageInDays), null, new string(hash, 64));
            var observation = new OrganizationObservation(new("deposit:" + key, "Exercice", "official_record", null, [],
                SourceRecordId: key), "declarant:" + key[..9], "Association fictive", "legal_unit", "unknown", null, [],
                ["siren:" + key[..9]], SirenEvidence: SirenEvidence.Attestation)
            { IdentifierOrigin = new("declarant:siren:" + key[..9], key, true) };
            return new(document, observation, 0);
        }

        await HistoricalFilings.AcceptAsync(dataSource, jo,
            [Filing(first, 'a', 2), Filing(second, 'b', 1), Filing(unselected, 'c', 20)], default);

        Assert.Equal(TimeSpan.FromDays(5), await RunAfterRestartAsync(jo));
        Assert.Equal(0, provider.Requests);

        clock.Now += TimeSpan.FromDays(5);
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(jo));
        Assert.Equal(1, provider.Requests);

        clock.Now = now;
        configuration[$"{AssociationAccountObservations.DepositsKey}:1"] = missing;
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(jo));
        Assert.Equal(2, provider.Requests);
        Assert.Equal(TimeSpan.FromHours(1), await RunAfterRestartAsync(bodacc));
        Assert.Equal(3, provider.Requests);

        async Task<TimeSpan> RunAfterRestartAsync(string source)
        {
            var schedule = Assert.Single(CanonicalWorker.EnabledSchedules(configuration), item => item.Source == source);
            using var worker = new CanonicalWorker.SnapshotCollection([schedule], services, dataSource, clock,
                NullLogger<CanonicalWorker.SnapshotCollection>.Instance);
            return await worker.RunOnceAsync(schedule, default);
        }
    });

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
