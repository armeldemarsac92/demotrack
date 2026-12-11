using System.Net;
using System.Text.Json;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ConceptDecisionEnrichment(ConceptDecisionStore decisions, DocumentAnalysisStore attempts,
    ConceptDecisionsClient client, IConfiguration configuration, NpgsqlDataSource dataSource) : IEnrichmentProvider
{
    private const string Section = "Canonical:ConceptDecisions:";
    public string Kind => ConceptDecisionStore.Kind;

    public bool CanQualify => configuration[Section + "Database"] is { } database &&
        database.StartsWith("demotrack_qualification", StringComparison.Ordinal) &&
        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database == database &&
        configuration[Section + "ProjectId"]?.StartsWith("proj_", StringComparison.Ordinal) == true;

    public bool CanRun(EnrichmentExecution execution) => CanQualify &&
        (execution == EnrichmentExecution.CommandLine || !string.IsNullOrWhiteSpace(configuration["OPENAI_API_KEY"]));

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        if (!CanQualify)
            return new("openai-access-pending", TimeSpan.FromHours(1));

        var apiKey = configuration["OPENAI_API_KEY"];
        var start = await decisions.BeginAsync(claim, !string.IsNullOrWhiteSpace(apiKey), token);
        return start.Kind switch
        {
            DocumentAnalysisStartKind.Submit => await SubmitAsync(start.Attempt!, apiKey!, token),
            DocumentAnalysisStartKind.Reuse => start.Attempt!.ResponseJson is { } json
                ? new(Outcome(Parse(json).Answer)) : new(start.Attempt.FailureOutcome ?? "openai-permanent-failure"),
            DocumentAnalysisStartKind.Unknown => new("openai-outcome-unknown", Continuation: start.Attempt!.Id.ToString()),
            DocumentAnalysisStartKind.BudgetDeferred => new(OpenAiBudget.DeferredOutcome, AlreadySettled: true),
            DocumentAnalysisStartKind.NoProviderAccess => new("openai-access-pending", TimeSpan.FromHours(1)),
            DocumentAnalysisStartKind.InputTooLarge => new("input-too-large"),
            DocumentAnalysisStartKind.TooExpensive => new("openai-too-expensive"),
            DocumentAnalysisStartKind.RecoveryInputChanged => new("openai-recovery-input-changed"),
            _ => new("superseded")
        };
    }

    private async Task<EnrichmentResult> SubmitAsync(DocumentAnalysisAttempt attempt, string apiKey, CancellationToken token)
    {
        ConceptDecisionsReply reply;
        try
        {
            reply = await client.CreateAsync(attempt.Id, attempt.RequestJson, apiKey, configuration[Section + "ProjectId"]!, token);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await attempts.RecordFailureAsync(attempt.Id, "openai-dns-error", retryable: true, timeout.Token);
            return new("openai-dns-error", Retryable: true);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await attempts.MarkUnknownAsync(attempt.Id, timeout.Token);
            token.ThrowIfCancellationRequested();
            return new("openai-outcome-unknown", Continuation: attempt.Id.ToString());
        }

        using var persistTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var persistToken = persistTimeout.Token;
        if (reply.StatusCode == HttpStatusCode.OK && reply.Json is { } json)
        {
            var (answer, usage, cost) = Parse(json);
            await decisions.RecordResponseAsync(attempt.Id, json, reply.ProviderRequestId, usage, cost, answer, persistToken);
            return new(Outcome(answer));
        }
        if (reply.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await attempts.RecordFailureAsync(attempt.Id, "openai-rate-limited", retryable: true, persistToken);
            return new("openai-rate-limited", reply.RetryAfter, Retryable: true);
        }
        if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
        {
            await attempts.RecordFailureAsync(attempt.Id, "openai-access-rejected", retryable: true, persistToken);
            return new("openai-access-rejected");
        }
        if (reply.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            await attempts.RecordFailureAsync(attempt.Id, "openai-request-refused", retryable: false, persistToken);
            return new("openai-request-refused");
        }

        await attempts.MarkUnknownAsync(attempt.Id, persistToken, reply.ProviderRequestId);
        return new("openai-outcome-unknown", Continuation: attempt.Id.ToString());
    }

    private static string Outcome(ConceptDecisionResult? answer) =>
        answer is null ? "concept-unreadable" : answer.Refused ? "concept-refused" : "concept-judgment-recorded";

    private static (ConceptDecisionResult? Answer, string? Usage, decimal? Cost) Parse(string json)
    {
        try
        {
            using var response = JsonDocument.Parse(json);
            var answer = ConceptDecisionsClient.DecodeAnswer(response.RootElement);
            var usage = ConceptDecisionsClient.DecodeUsage(response.RootElement);
            return (answer, usage is null ? null : response.RootElement.GetProperty("usage").GetRawText(), usage?.CostUsd);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
