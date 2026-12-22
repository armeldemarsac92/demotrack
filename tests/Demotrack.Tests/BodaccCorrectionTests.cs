using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class BodaccCorrectionTests
{
    [PostgreSqlFact]
    public Task WithdrawingOneNoticeEditionWithdrawsAllItsEditions() =>
        WithDatabase(async (dataSource, db) =>
        {
            await db.ExecuteAsync("""
                INSERT INTO ingestion.source (key) VALUES ('bodacc') ON CONFLICT DO NOTHING;
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                SELECT 'bodacc', 'B202000011234', version, 'BODACC', 'Annonce', 'https://example.test/annonce',
                       'Test', now(), repeat(digest, 64)
                FROM (VALUES ('notice-version-1', 'a'), ('notice-version-2', 'b')) AS edition(version, digest);
                """);

            await new SnapshotStore(dataSource).WithdrawAsync("bodacc", "document", "notice-version-1", default);

            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(DISTINCT id) FROM ingestion.withdrawn_document
                WHERE source = 'bodacc' AND withdrawal_key = 'B202000011234'
                """));
        });

    [PostgreSqlFact]
    public Task AnEligibleMandateCanBeCheckedAgainAfterSixTransientFailures() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string xml = """
                <declarations><declaration>
                  <uuid>00000000-0000-4000-8000-000000000001</uuid><declarationVersion>1</declarationVersion>
                  <dateDepot>01/02/2025</dateDepot>
                  <participationDirigeantDto><items><items>
                    <nomSociete>Atelier de test</nomSociete><activite>Présidente</activite>
                    <dateDebut>01/03/2024</dateDebut><dateFin>01/06/2024</dateFin>
                  </items></items></participationDirigeantDto>
                  <general><typeDeclaration><id>DI</id></typeDeclaration>
                    <declarant><prenom>Camille</prenom><nom>Témoin-Exemple</nom></declarant>
                  </general>
                </declaration></declarations>
                """;
            var retryAfter = TimeSpan.FromMinutes(30);
            using var provider = new MandateProvider(xml, retryAfter);
            await using var services = new ServiceCollection().BuildServiceProvider();
            var clock = TimeProvider.System;
            var export = await new HatvpConnector(provider, clock).ReadAsync(default);
            var entered = clock.GetUtcNow().AddDays(-1);
            var snapshot = HatvpObservations.BuildSnapshot(export with { ExportLastModified = entered }, default) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["declaration"] = 1 }
            };
            var accepted = await new SnapshotStore(dataSource).AcceptAsync(snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default,
                deliveryGeneration: 0);

            const string eligibility = "SELECT position_key, request_hash FROM ingestion.eligible_bodacc_mandate";
            var mandate = await db.QuerySingleAsync<(string RequestKey, string RequestHash)>(eligibility);
            var request = new { mandate.RequestKey };
            const string makeDue = """
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'bodacc' AND request_key = @RequestKey
                """;
            var worker = new BodaccMandates(dataSource, provider, clock, services);
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                Assert.Equal("retry", await worker.RunAsync(1, default));
                await db.ExecuteAsync(makeDue, request);
            }

            var failureStarted = DateTime.UtcNow;
            Assert.Equal("rate-limited", await worker.RunAsync(1, default));
            var retry = await db.QuerySingleAsync<(int Attempts, DateTime Due, string Outcome, bool Released)>("""
                SELECT attempts, next_attempt_at, outcome, lease_token IS NULL AND lease_expires_at IS NULL
                FROM knowledge.enrichment_request WHERE kind = 'bodacc' AND request_key = @RequestKey
                """, request);
            Assert.Equal(0, retry.Attempts);
            Assert.Equal("rate-limited", retry.Outcome);
            Assert.True(retry.Released);
            Assert.True(retry.Due >= failureStarted.AddDays(1));
            var blockedUntil = await db.QuerySingleAsync<DateTime>("""
                SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = 'bodacc'
                """);
            Assert.InRange(blockedUntil, failureStarted.Add(retryAfter), DateTime.UtcNow.Add(retryAfter));

            var restarted = new BodaccMandates(dataSource, provider, clock, services);
            Assert.Equal(mandate, await db.QuerySingleAsync<(string, string)>(eligibility));

            // Advance the stored deadlines independently so the two waits need no wall-clock time.
            await db.ExecuteAsync(makeDue, request);
            Assert.Equal("idle", await restarted.RunAsync(1, default));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = @Due
                WHERE kind = 'bodacc' AND request_key = @RequestKey;
                UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = statement_timestamp()
                WHERE provider = 'bodacc'
                """, new { retry.Due, mandate.RequestKey });
            Assert.Equal("idle", await restarted.RunAsync(1, default));
            Assert.Equal(6, provider.BodaccRequests);

            await db.ExecuteAsync(makeDue, request);
            Assert.Equal("no-result", await restarted.RunAsync(1, default));
            Assert.Equal(7, provider.BodaccRequests);

            // A crash on the last claim leaves no worker to finish the cycle.
            var queue = new EnrichmentQueue(dataSource);
            foreach (var renewExport in new[] { false, true })
            {
                var calls = provider.BodaccRequests;
                await db.ExecuteAsync("""
                    UPDATE knowledge.enrichment_request SET attempts = 5, next_attempt_at = statement_timestamp()
                    WHERE kind = 'bodacc' AND request_key = @RequestKey
                    """, request);
                var lost = await queue.ClaimAsync("bodacc", default, requireAdmission: true);
                Assert.NotNull(lost);
                Assert.Equal(6, lost.Attempts);
                Assert.Equal("idle", await restarted.RunAsync(1, default));

                var expiry = await db.QuerySingleAsync<DateTime>("""
                    UPDATE knowledge.enrichment_request SET lease_expires_at = statement_timestamp() - interval '1 second'
                    WHERE lease_token = @LeaseToken RETURNING lease_expires_at
                    """, new { lost.LeaseToken });
                Assert.False(await queue.FinishAsync(lost, "refused", default));
                var recovered = new BodaccMandates(dataSource, provider, clock, services);
                if (renewExport)
                {
                    using var renewed = new MandateProvider(xml + "\n", retryAfter);
                    var next = await new HatvpConnector(renewed, clock).ReadAsync(default);
                    var same = HatvpObservations.BuildSnapshot(next with { ExportLastModified = entered.AddHours(1) }, default)
                        with
                    { MinimumCoverage = snapshot.MinimumCoverage };
                    var edition = await new SnapshotStore(dataSource).AcceptAsync(same, default);
                    Assert.Equal("accepted", edition.Outcome);
                    Assert.Equal("idle", await recovered.RunAsync(1, default));
                    await new IdentityProjection(dataSource).ProjectAsync(
                        ObservationBatchAccepted.Create(edition.BatchId!.Value, same.Source, edition.Revision), default,
                        deliveryGeneration: 0);
                }

                Assert.Equal("idle", await recovered.RunAsync(1, default));
                var due = await db.QuerySingleAsync<DateTime>("""
                    SELECT next_attempt_at FROM knowledge.enrichment_request
                    WHERE kind = 'bodacc' AND request_key = @RequestKey AND attempts = 0 AND outcome = 'retry'
                      AND lease_token IS NULL AND lease_expires_at IS NULL
                    """, request);
                Assert.Equal(expiry.AddDays(1), due);
                Assert.Equal(calls, provider.BodaccRequests);
                await db.ExecuteAsync(makeDue, request);
                Assert.Equal("no-result", await recovered.RunAsync(1, default));
                Assert.Equal(calls + 1, provider.BodaccRequests);
            }
        });

    [Theory]
    [InlineData("complete")]
    [InlineData("unreadable")]
    [InlineData("throttled")]
    [InlineData("refused-and-throttled")]
    public async Task ReportsTheOriginalNoticeEvenWhenAnotherCorrectionPageIsUnreadable(string response)
    {
        const string original = "B202000011234";
        const string supporting = "B202000024321";
        using var client = new HttpClient(new CorrectionResponse(response));
        var revoked = new List<string>();
        Task<bool> ReadAsync() => BodaccNotices.NoCorrectionAsync(client, [original, supporting, "B202000037654"],
            new DateOnly(2020, 1, 1), new DateOnly(2026, 12, 7), CancellationToken.None,
            requireComplete: true, reportCorrection: revoked.Add);

        if (response == "throttled")
            await Assert.ThrowsAsync<BodaccRetryAfterException>(ReadAsync);
        else if (response == "refused-and-throttled")
        {
            var failure = await Assert.ThrowsAsync<BodaccHistoryIncompleteException>(ReadAsync);
            Assert.True(failure.Refused);
            Assert.Equal(TimeSpan.FromMinutes(3), failure.RetryAfter);
        }
        else if (response == "unreadable")
            await Assert.ThrowsAsync<BodaccHistoryIncompleteException>(ReadAsync);
        else
            Assert.False(await ReadAsync());
        Assert.Equal([original], revoked);
    }

    [Theory]
    [InlineData("Présidente : TÉMOIN, Camille", true, false)]
    [InlineData("Présidente : EXEMPLE, Jeanne", false, false)]
    [InlineData("Camille TÉMOIN n’est plus présidente", false, true)]
    [InlineData("Camille TÉMOIN cesse ses fonctions de présidente", false, true)]
    [InlineData(null, false, true)]
    public async Task ASecondNoticeCanConfirmContradictOrEndTheMandate(string? second, bool confirmed, bool ended)
    {
        const string siren = "123456782";
        BodaccNotice Notice(int day, string? text)
        {
            var company = new BodaccCompany("pm", "Atelier de test", null, new(siren), "Société anonyme", text,
                JsonSerializer.SerializeToElement(new { }));
            return new BodaccNotice($"B2024000{day}100", new DateOnly(2024, 4, day), "annonce",
                text is null ? "radiation" : "modification", [siren], JsonSerializer.Serialize(new BodaccPeople(company)),
                null, text is null ? """{"radiationPM":"O"}""" : null);
        }

        var first = Notice(1, "Présidente : TÉMOIN, Camille en fonction le 15 mars 2024");
        var history = JsonSerializer.Serialize(new { total_count = 2, results = new[] { first, Notice(2, second) } });
        var search = JsonSerializer.Serialize(new { total_count = 1, results = new[] { first } });
        using var client = new HttpClient(new CorrectionResponse("complete", history, search));
        var result = await BiographyBodaccEvidence.CheckMandateAsync(client, TimeProvider.System, "Camille", "Témoin",
            "Atelier de test", "Présidente", new(2024, 3, 1), new(2024, 6, 1), "2024-03-01", "2024-06-01",
            (_, _, _) => Task.FromResult<BodaccAdministrationFact[]>([]), _ => Assert.Fail(), CancellationToken.None);
        Assert.Equal(ended ? siren : null, result.EndedSiren);
        Assert.Equal(confirmed, result.Attestation is not null);
        if (result.Attestation is { } pair)
        {
            Assert.Equal(2, pair.Sources.Length);
            Assert.Contains("2024-03-15", pair.Sources[0].VerifiedFactsJson);
            Assert.DoesNotContain("effectiveOn", pair.Sources[1].VerifiedFactsJson);
        }
    }

    private sealed class MandateProvider(string xml, TimeSpan retryAfter) : HttpMessageHandler, IHttpClientFactory
    {
        public int BodaccRequests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == HatvpConnector.ExportUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(xml, Encoding.UTF8, "application/xml")
                });

            BodaccRequests++;
            return Task.FromResult(BodaccRequests switch
            {
                < 6 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                6 => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new(retryAfter) }
                },
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent("""{"total_count":0,"results":[]}""", Encoding.UTF8, "application/json")
                }
            });
        }
    }

    private sealed class CorrectionResponse(string response, string? history = null, string? search = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            if (response == "refused-and-throttled" && query.Contains("20200003", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (response is "throttled" or "refused-and-throttled" && query.Contains("20200002", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new(TimeSpan.FromMinutes(3)) }
                });
            var content = query.Contains("20200001", StringComparison.Ordinal)
                ? """
                  {"total_count":1,"results":[{"parutionavisprecedent":"{\"nomPublication\":\"BODACC B\",\"numeroParution\":\"20200001\",\"numeroAnnonce\":\"001234\"}"}]}
                  """
                : response == "unreadable" ? "{" : """{"total_count":0,"results":[]}""";
            if (history is not null && !query.Contains("parutionavisprecedent", StringComparison.Ordinal))
                content = query.Contains("radiationaurcs", StringComparison.Ordinal) ? history : search!;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
        }
    }
}
