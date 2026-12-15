using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class BodaccCorrectionTests
{
    [Theory]
    [InlineData("complete")]
    [InlineData("unreadable")]
    [InlineData("throttled")]
    public async Task ReportsTheOriginalNoticeEvenWhenAnotherCorrectionPageIsUnreadable(string response)
    {
        const string original = "B202000011234";
        const string supporting = "B202000024321";
        using var client = new HttpClient(new CorrectionResponse(response));
        var revoked = new List<string>();
        Task<bool> ReadAsync() => BodaccNotices.NoCorrectionAsync(client, [original, supporting],
            new DateOnly(2020, 1, 1), new DateOnly(2026, 12, 7), CancellationToken.None,
            requireComplete: true, reportCorrection: revoked.Add);

        if (response == "throttled")
            await Assert.ThrowsAsync<BodaccRetryAfterException>(ReadAsync);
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

    private sealed class CorrectionResponse(string response, string? history = null, string? search = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            if (response == "throttled" && query.Contains("20200002", StringComparison.Ordinal))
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
