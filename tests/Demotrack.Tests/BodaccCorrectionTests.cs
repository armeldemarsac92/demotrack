using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class BodaccCorrectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsTheOriginalNoticeEvenWhenAnotherCorrectionPageIsUnreadable(bool incomplete)
    {
        const string original = "B202000011234";
        const string supporting = "B202000024321";
        using var client = new HttpClient(new CorrectionResponse(incomplete));
        var revoked = new List<string>();
        Task<bool> ReadAsync() => BodaccNotices.NoCorrectionAsync(client, [original, supporting],
            new DateOnly(2020, 1, 1), new DateOnly(2026, 12, 7), CancellationToken.None,
            requireComplete: true, reportCorrection: revoked.Add);

        if (incomplete)
            await Assert.ThrowsAsync<BodaccHistoryIncompleteException>(ReadAsync);
        else
            Assert.False(await ReadAsync());
        Assert.Equal([original], revoked);
    }

    private sealed class CorrectionResponse(bool incomplete) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri!.Query.Contains("20200001", StringComparison.Ordinal)
                ? """
                  {"total_count":1,"results":[{"parutionavisprecedent":"{\"nomPublication\":\"BODACC B\",\"numeroParution\":\"20200001\",\"numeroAnnonce\":\"001234\"}"}]}
                  """
                : incomplete ? "{" : """{"total_count":0,"results":[]}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
        }
    }
}
