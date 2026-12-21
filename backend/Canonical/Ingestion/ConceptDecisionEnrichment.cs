using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ConceptDecisionEnrichment(NpgsqlDataSource dataSource, IConfiguration configuration, IHttpClientFactory clients)
{
    private const string Section = "Canonical:ConceptDecisions";
    private readonly ConceptDecisionStore questions = new(dataSource);
    private readonly DocumentAnalysisStore attempts = new(dataSource);
    private readonly EnrichmentQueue queue = new(dataSource);

    public bool CanQualify => Qualification() is not null;

    internal static void Register(IServiceCollection services) => services.TryAddSingleton<ConceptDecisionEnrichment>();

    private string? Qualification()
    {
        var settings = configuration.GetSection(Section);
        var database = settings["Database"];
        var project = settings["ProjectId"];
        if (database is null || !(database == "demotrack_qualification" ||
            database.StartsWith("demotrack_qualification_", StringComparison.Ordinal)) ||
            new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database != database ||
            project is not { Length: > 5 } || !project.StartsWith("proj_", StringComparison.Ordinal) ||
            !project.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            project == configuration["Canonical:DocumentAnalysis:ProjectId"] || settings["Region"] != "Global" ||
            !bool.TryParse(settings["Anonymized"], out var anonymous) || !anonymous)
            return null;
        return project;
    }

    private string? Authorization(string key, string project, bool upload = false)
    {
        var destination = DocumentExtraction.Digest("Global:" + project);
        var matches = configuration.GetSection(Section + ":Approvals").GetChildren()
            .Where(item => item["ReuseKey"] == key).Take(2).ToArray();
        string[] fields = ["ReuseKey", "Destination", "Reference", "MayUpload"];
        return matches is [var approval] && approval["Destination"] == destination &&
            (!upload || bool.TryParse(approval["MayUpload"], out var allowed) && allowed) &&
            approval["Reference"] is { Length: > 0 and <= 256 } reference && !string.IsNullOrWhiteSpace(reference) &&
            !reference.Any(char.IsControl) && approval.GetChildren().All(item => fields.Contains(item.Key, StringComparer.OrdinalIgnoreCase))
            ? reference : null;
    }

    internal static async Task<ConceptDecisionPair> ReadPairAsync(Stream input, CancellationToken token)
    {
        var buffer = new byte[8 * 1024 + 1];
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (count == buffer.Length)
            throw new InvalidDataException("La paire dépasse la taille autorisée.");
        return JsonSerializer.Deserialize<ConceptDecisionPair>(buffer.AsSpan(0, count), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true
        }) ?? throw new InvalidDataException("Une paire JSON de descriptions anonymes est requise.");
    }

    internal Task<string> QueueAsync(ConceptDecisionPair pair, CancellationToken token)
    {
        if (!CanQualify)
            throw new InvalidDataException("Une base et un projet de qualification privés ainsi que l’attestation de descriptions anonymes sont requis.");
        return questions.QueueAsync(pair, token);
    }

    internal async Task<string> RunAsync(CancellationToken token)
    {
        if (Qualification() is not { } project)
            return "concept-qualification-required";

        // The qualification project has its own files. It shares the ledger,
        // queue, HTTP policy, response processing and cleanup with other jobs.
        using var http = clients.CreateClient(nameof(LunaResponses));
        var key = configuration["OPENAI_API_KEY"];
        var client = new LunaResponses(http, key ?? string.Empty, project, europe: false);
        var online = !string.IsNullOrWhiteSpace(key);
        var source = new DocumentBatchSource(ConceptDecisionStore.Kind, configuration,
            (_, _, _) => Task.FromResult<HashSet<long>>([]))
        {
            AllowedAttempts = (db, ids, ct) => ConceptDecisionBinding.AllowedAsync(db, ids, client,
                id => Qualification() == project ? Authorization(id, project, upload: true) : null, ct)
        };
        var unknown = await questions.RecoverAsync(token);
        await queue.RecoverExpiredAsync(ConceptDecisionStore.Kind, 16, 1, "SELECT 1", token);
        var claim = await queue.ClaimAsync(ConceptDecisionStore.Kind, token);
        var outcome = claim is null ? null : await EvaluateAsync(claim, client, project, online && source.CanSubmit(), token);

        if (online)
        {
            await new DocumentBatches(dataSource, client, new Dictionary<string, DocumentBatchSource> { [source.Source] = source },
                logger: null).ProcessAsync(token);
        }
        if (outcome is not null)
            return outcome;
        if (unknown)
            return "openai-outcome-unknown";
        if (!await questions.IsWaitingAsync(client.Destination, token))
            return "idle";
        return online ? "openai-batch" : "openai-access-pending";
    }

    private async Task<string> EvaluateAsync(EnrichmentClaim claim, LunaResponses client, string project, bool online,
        CancellationToken token)
    {
        if (Authorization(claim.RequestKey, project) is not { } reference)
            return await DeferAsync(claim, "concept-authorization-pending", token);
        var pair = await questions.ReadAsync(claim.RequestKey, token);
        if (pair is null)
        {
            var archived = await questions.ReadArchiveAsync(claim.RequestKey, token);
            if (Qualification() != project || Authorization(claim.RequestKey, project) != reference)
                return await DeferAsync(claim, "concept-authorization-pending", token);
            var result = archived?.Matches(claim.RequestKey) == true
                ? archived.Refused ? "concept-refused" : "concept-judgment-recorded"
                : "concept-incompatible";
            await queue.FinishAsync(claim, result, token);
            return result;
        }

        var request = ConceptJudgment.Prepare(client, pair);
        var binding = new ConceptDecisionBinding(reference, request);
        var input = new DocumentAnalysisInput(claim.RequestKey, LunaResponses.Model, ConceptDecisionStore.ContractVersion,
            ConceptJudgment.PromptVersion, ConceptDecisionStore.SchemaVersion, Binding: binding);
        var upload = Qualification() == project && Authorization(claim.RequestKey, project, upload: true) == reference;
        var start = await attempts.BeginAsync(claim, input, online && upload ? request : null, token);
        switch (start.Kind)
        {
            case DocumentAnalysisStartKind.NoProviderAccess:
                return await DeferAsync(claim, upload ? "openai-access-pending" : "concept-authorization-pending", token);
            case DocumentAnalysisStartKind.TooExpensive:
                await queue.FinishAsync(claim, "openai-too-expensive", token);
                return "openai-too-expensive";
            case DocumentAnalysisStartKind.Unknown:
                return "openai-outcome-unknown";
            case DocumentAnalysisStartKind.BatchPending:
                return "openai-batch";
            case DocumentAnalysisStartKind.BudgetDeferred:
                return OpenAiBudget.DeferredOutcome;
            case DocumentAnalysisStartKind.Withdrawn:
                return await DeferAsync(claim, "concept-authorization-pending", token);
            case DocumentAnalysisStartKind.Reuse when start.Attempt is { } attempt:
                claim = claim with { Continuation = attempt.Id.ToString() };
                if (Qualification() != project || Authorization(claim.RequestKey, project) != reference)
                    return await DeferAsync(claim, "concept-authorization-pending", token);
                var answer = attempt.ResponseJson is { } body ? ConceptJudgment.Read(body) : null;
                var outcome = answer?.Outcome ?? attempt.FailureOutcome ?? "concept-unreadable";
                return await questions.FinishAsync(claim, attempt.Id, outcome, answer, attempt.ResponseJson, token);
            default:
                return "superseded";
        }
    }

    private async Task<string> DeferAsync(EnrichmentClaim claim, string outcome, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await EnrichmentQueue.FinishAsync(connection, null, claim, outcome, DateTimeOffset.UtcNow.AddMinutes(5), false, token);
        return outcome;
    }

}
