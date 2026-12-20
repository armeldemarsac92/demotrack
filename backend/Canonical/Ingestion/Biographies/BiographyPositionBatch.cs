using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

// One pair of independent readings covers these candidates. A lost
// permission or a missing answer leaves the entire batch unverified.
internal sealed record BiographyPositionBatch(PriorPosition[] History, int Offset,
    JointDocumentBinding? Binding = null, Guid? First = null, Guid? Second = null,
    string? Reason = null, BiographyPositionEvidence? Evidence = null)
{
    internal PositionRelationAssessment[] Assessments { get; init; } = [];

    internal PriorPosition? Prior(int candidate) => candidate > Offset && candidate <= Offset + History.Length
        ? History[candidate - Offset - 1] : null;

    internal async Task<BiographyPositionBatch> ReadAsync(NpgsqlDataSource database, NpgsqlConnection db, NoticeReading notice,
        IConfiguration configuration, string source, DocumentExtraction extraction, PositionRelationProposal[] questions, CancellationToken token)
    {
        var input = notice.Input;
        var evidence = await BiographyPositionEvidence.ReadAsync(db, source, input, History, token);
        if (evidence is null)
            return this with { Reason = "evidence-unavailable" };
        if (!evidence.Permitted(configuration, source))
            return this with { Reason = "transfer-pending" };
        bool Allowed()
        {
            if (!BiographyCapture.Permitted(configuration, source, input) ||
                !evidence.Permitted(configuration, source))
                return false;
            using var connection = database.OpenConnection();
            return BiographyCaptureRepository.IsCurrentMember(connection, source, input.ArchiveSha256, notice.DocumentId);
        }

        var candidates = evidence.Candidates.Select(c => c with { N = c.N + Offset }).ToArray();
        var context = new PositionRelationContext(input.Subject!, input.Passages, candidates, questions);
        var approvals = evidence.Approvals;
        var binding = new JointDocumentBinding(source, notice.Approval, approvals, evidence.Observations);
        var evaluation = this with { Binding = binding, Evidence = evidence };
        try
        {
            var first = await extraction.ComparePositionsAsync(notice.Approval, context, approvals, false, Allowed, binding, token, evidence.PassageCounts);
            if (first.Attempt is null)
                return evaluation with { Reason = first.Outcome };
            // An interruption must not turn a contested amendment into an independent exercise.
            evaluation = evaluation with { First = first.Attempt, Assessments = PositionRelation.Check(context, first.Judgments, []) };
            var second = await extraction.ComparePositionsAsync(notice.Approval, context, approvals, true, Allowed, binding, token, evidence.PassageCounts);
            if (second.Attempt is null)
                return evaluation with { Reason = second.Outcome };
            return evaluation with
            {
                Second = second.Attempt,
                Reason = first.Complete && second.Complete ? null : "partial-review",
                Assessments = PositionRelation.Check(context, first.Judgments, second.Judgments)
            };
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return evaluation with { Reason = "submission-unresolved" };
        }
    }

    internal async Task<BiographyPositionBatch> RecheckAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        IConfiguration configuration, string source, long documentId, CancellationToken token)
    {
        if (Reason is not null)
            return this;
        return Evidence?.Permitted(configuration, source) is true && await Binding!.IsAvailableAsync(db, tx, token) &&
            await BiographyCaptureRepository.AnswersAvailableAsync(db, tx, documentId, First, Second, token)
            ? this : this with { Reason = "evidence-unavailable" };
    }
}
