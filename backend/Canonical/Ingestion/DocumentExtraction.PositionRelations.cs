using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed partial class DocumentExtraction
{
    private const string RelationContract = "position-relations-v1";

    private sealed record RelationComparison(PositionRelationContext Context, DocumentApproval[] Historical, bool Independent,
        IAnalysisBinding Binding, int[][]? HistoricalPassageCounts);

    internal sealed record PositionComparison(Guid? First, Guid? Second, string? Reason, PositionRelationAssessment[] Assessments);

    internal async Task<PositionComparison> ReviewPositionsAsync(DocumentApproval approval, PositionRelationContext context,
        DocumentApproval[] historical, Func<bool> permitted, JointDocumentBinding binding, CancellationToken token,
        int[][]? passageCounts = null)
    {
        PositionComparison result = new(null, null, null, []);
        try
        {
            var first = await ComparePositionsAsync(approval, context, historical, false, permitted, binding, token, passageCounts);
            if (first.Attempt is null)
                return result with { Reason = first.Outcome };
            // An interruption must not turn a contested amendment into an independent exercise.
            result = result with { First = first.Attempt, Assessments = PositionRelation.Check(context, first.Judgments, []) };
            var second = await ComparePositionsAsync(approval, context, historical, true, permitted, binding, token, passageCounts);
            if (second.Attempt is null)
                return result with { Reason = second.Outcome };
            // Both initial answers remain intact. Only request a complement on
            // a later pass, after the missing candidates have been recorded.
            var targets = context.Candidats.Select(c => c.N).ToArray();
            var missingFirst = targets.Except(first.Judgments.Select(j => j.Candidat)).ToArray();
            var missingSecond = targets.Except(second.Judgments.Select(j => j.Candidat)).ToArray();
            var supplementFirst = new Supplement();
            var supplementSecond = new Supplement();
            if (first.Complete && second.Complete && (missingFirst.Length != 0 || missingSecond.Length != 0))
            {
                var pending = await PositionRelationRepository.PendingCandidatesAsync(dataSource, approval.DocumentId,
                    first.Attempt.Value, second.Attempt.Value, token);
                await CompleteAsync(supplementFirst, missingFirst.Intersect(pending).ToArray(), false);
                await CompleteAsync(supplementSecond, missingSecond.Intersect(pending).ToArray(), true);
            }
            var assessments = PositionRelation.Check(context, [.. first.Judgments, .. supplementFirst.Judgments],
                [.. second.Judgments, .. supplementSecond.Judgments]);
            var unresolved = supplementFirst.Unanswered.Union(supplementSecond.Unanswered)
                .Select(n => new PositionRelationAssessment(n, null, [], [], null, "supplement-inconclusive", null));
            return result with
            {
                Second = second.Attempt,
                Reason = first.Complete && second.Complete ? null : "partial-review",
                Assessments = assessments.Concat(unresolved).Select(a => a with
                {
                    FirstSupplement = supplementFirst.AttemptFor(a.Candidat),
                    SecondSupplement = supplementSecond.AttemptFor(a.Candidat)
                }).ToArray()
            };

            async Task CompleteAsync(Supplement supplement, int[] missing, bool independent)
            {
                while (missing.Length > 0)
                {
                    var answer = await ComparePositionsAsync(approval, context with { ACompleter = missing }, historical,
                        independent, permitted, binding, token, passageCounts);
                    if (answer.Attempt is not { } attempt)
                        return;
                    var addressed = answer.Judgments.Where(j => missing.Contains(j.Candidat)).ToArray();
                    if (!answer.Complete || addressed.Length == 0)
                    {
                        // The reply is durable. Replaying this exact question
                        // cannot supply another judgment for these candidates.
                        supplement.Stop(attempt, missing);
                        return;
                    }
                    supplement.Include(attempt, addressed);
                    missing = missing.Except(addressed.Select(j => j.Candidat)).ToArray();
                }
            }
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return result with { Reason = "submission-unresolved" };
        }
    }

    private sealed class Supplement
    {
        private readonly Dictionary<int, Guid> attempts = [];
        internal List<PositionRelationJudgment> Judgments { get; } = [];
        internal int[] Unanswered { get; private set; } = [];

        internal void Stop(Guid attempt, int[] missing)
        {
            Unanswered = missing;
            foreach (var n in missing)
                attempts[n] = attempt;
        }

        internal void Include(Guid attempt, PositionRelationJudgment[] judgments)
        {
            Judgments.AddRange(judgments);
            foreach (var judgment in judgments)
                attempts[judgment.Candidat] = attempt;
        }

        internal Guid? AttemptFor(int n) => attempts.TryGetValue(n, out var attempt) ? attempt : null;
    }

    internal async Task<(string Outcome, Guid? Attempt, PositionRelationJudgment[] Judgments, bool Complete)> ComparePositionsAsync(
        DocumentApproval approval, PositionRelationContext context, DocumentApproval[] historical, bool independent,
        Func<bool> permitted, IAnalysisBinding binding, CancellationToken token, int[][]? historicalPassageCounts = null)
    {
        if (!permitted())
            return ("transfer-pending", null, [], false);
        var (outcome, key) = await RunStageAsync(approval, token, null, permitted, requireCurrentEdition: false,
            comparison: new(context, historical, independent, binding, historicalPassageCounts));
        if (outcome is not ("verified" or "no-anchored-fact") || key is null)
            return (outcome, null, [], false);

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        // A completed request has no lease. Its exact identity still determines which
        // current and historical permissions must be checked before an offline replay.
        var generation = PositionRelation.Question(independent, context.SamePublication, context.ACompleter is not null).Generation;
        var replay = new EnrichmentClaim(Kind, key["reading:".Length..], approval.DocumentId, 0, Guid.Empty, generation);
        if (!await binding.IsAvailableAsync(db, tx, replay, token) || !permitted())
            return ("withdrawn", null, [], false);
        var answer = await db.QuerySingleOrDefaultAsync<(Guid Id, string Facts, string Response)>(new CommandDefinition("""
            SELECT a.id, a.anchored_facts::text, a.response_json FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
            WHERE (d.id, d.sha256, d.input_sha256) = (@DocumentId, @Sha256, @InputSha256)
              AND b.request_key = @key AND b.withdrawn_at IS NULL
              AND a.contract_version = @RelationContract AND a.status = 'response_received'
              AND a.payload_redacted_at IS NULL AND a.conversion_generation = @generation
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, key, RelationContract, generation },
            tx, cancellationToken: token));
        if (answer.Facts is null || !permitted())
            return ("withdrawn", null, [], false);
        var judgments = JsonSerializer.Deserialize<PositionRelationJudgment[]>(answer.Facts, Fields)!;
        // A truncated answer can retain useful objections. A malformed or
        // omitted last line must not turn it into a complete comparison.
        var complete = false;
        try
        {
            complete = ArchivedDocumentAnalysis.ReadCompletedText(answer.Response) is { } text &&
                text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length == judgments.Length;
        }
        catch (JsonException)
        {
            // The original response remains available for a compatible reprocessing.
        }
        return (outcome, answer.Id, judgments, complete);
    }

    private static async Task<string?> RelationFingerprintAsync(NpgsqlConnection db, Capture current,
        DocumentApproval approval, RelationComparison comparison, string input, CancellationToken token)
    {
        var context = comparison.Context;
        var counts = comparison.HistoricalPassageCounts ?? context.Candidats.Select(c => new[] { c.Passages.Length }).ToArray();
        if (context.Candidats.Length == 0 || context.Candidats.Length != counts.Length ||
            counts.Sum(c => c.Length) != comparison.Historical.Length ||
            !MatchesPassages(context.Passages, current.Passages))
            return null;

        var captures = (await db.QueryAsync<(long Id, string Sha256, string InputSha256, string Json)>(new CommandDefinition("""
            SELECT d.id, d.sha256, d.input_sha256,
                (d.analysis_input || jsonb_build_object('ContentKey', ingestion.reading_content_key(d.source, d.analysis_input)))::text
            FROM ingestion.available_document_reading d
            WHERE d.id = ANY(@ids)
            """, new { ids = comparison.Historical.Select(h => h.DocumentId).Distinct().ToArray() }, cancellationToken: token)))
            .ToDictionary(d => d.Id);

        var pieces = new List<string> { PieceFingerprint(approval.Sha256, current) };
        var historyIndex = 0;
        for (var i = 0; i < context.Candidats.Length; i++)
        {
            var passages = context.Candidats[i].Passages;
            var offset = 0;
            if (counts[i].Length == 0)
                return null;
            foreach (var count in counts[i])
            {
                if (count < 1 || count > passages.Length - offset)
                    return null;
                var history = comparison.Historical[historyIndex++];
                if (!captures.TryGetValue(history.DocumentId, out var document) || document.Sha256 != history.Sha256 ||
                    document.InputSha256 != history.InputSha256 || JsonSerializer.Deserialize<Capture>(document.Json, Strict) is not { } capture ||
                    capture.Destination != current.Destination || string.IsNullOrWhiteSpace(capture.Authorization) ||
                    capture.Notice is { } notice && (string.IsNullOrWhiteSpace(notice.Source) || string.IsNullOrWhiteSpace(notice.Reproduction)) ||
                    !MatchesPassages(passages[offset..(offset + count)], capture.Passages))
                    return null;
                pieces.Add(PieceFingerprint(history.Sha256, capture));
                offset += count;
            }
            if (offset != passages.Length)
                return null;
        }
        return Digest(JsonSerializer.Serialize(new { Context = Digest(input), Pieces = pieces }));

        static string PieceFingerprint(string sha256, Capture capture) =>
            Digest(JsonSerializer.Serialize(new { Sha256 = sha256, capture.ContentKey, capture.Notice }));

        // The title remains passage 1. Restrict any selection to the exact approved
        // passages in their original order, without consulting the unapproved body.
        static bool MatchesPassages(string[] selected, string[] approved)
        {
            if (selected.Length == 0 || approved.Length == 0 || selected[0] != approved[0] || selected.Any(string.IsNullOrWhiteSpace))
                return false;
            var index = 1;
            foreach (var passage in approved.Skip(1))
                if (index < selected.Length && passage == selected[index])
                    index++;
            return index == selected.Length;
        }
    }

    private async Task<string?> SubmitRelationAsync(IAnalysisBinding binding, Func<bool> permitted, EnrichmentClaim claim,
        DocumentAnalysisAttempt attempt, DocumentAnalysisStore store, DocumentApproval approval, CancellationToken token)
    {
        Task<string?>? submission = null;
        await using (var db = await dataSource.OpenConnectionAsync(token))
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            // Hold the source and binding locks until dispatch starts, as a withdrawal
            // between reservation and transfer must prevent sending historical passages.
            if (await binding.IsAvailableAsync(db, tx, claim, token) &&
                await EnrichmentQueue.LockCurrentAsync(db, tx, claim with { Continuation = attempt.Id.ToString() }, token) &&
                await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT true FROM knowledge.document_analysis_binding b
                    JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                    JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
                    WHERE (d.id, d.sha256, d.input_sha256) = (@DocumentId, @Sha256, @InputSha256)
                      AND b.request_key = 'reading:' || @RequestKey AND b.withdrawn_at IS NULL
                      AND a.id = @Id AND a.payload_redacted_at IS NULL AND a.request_json = @RequestJson
                      AND a.status = 'submission_started' AND a.origin_lease_token = @LeaseToken
                    FOR SHARE OF b, a
                    """, new
                {
                    approval.DocumentId,
                    approval.Sha256,
                    approval.InputSha256,
                    claim.RequestKey,
                    claim.LeaseToken,
                    attempt.Id,
                    attempt.RequestJson
                }, tx, cancellationToken: token)) && permitted())
            {
                submission = luna!.SubmitAsync(claim, attempt, store, token);
            }
        }
        if (submission is not null)
            return await submission;
        await store.RejectAsync(claim, attempt.Id, "transfer-pending", DateTimeOffset.UtcNow, token);
        return "transfer-pending";
    }
}
