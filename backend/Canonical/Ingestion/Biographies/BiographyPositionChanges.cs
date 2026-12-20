using Demotrack.Canonical.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

// Prepare the comparison outside the publication transaction. A lost comparison
// cannot invalidate the independent exercises found in this or another notice.
internal sealed record BiographyPositionChanges(NoticeReading Notice, PriorPosition[] History, BiographyFact[] Proposals,
    JointDocumentBinding? Binding = null, Guid? First = null, Guid? Second = null, PositionRelationAssessment[]? Assessments = null,
    string? Reason = null, bool Retry = false, BiographyPositionEvidence? Evidence = null)
{
    internal static async Task<BiographyPositionChanges?> CompareAsync(NpgsqlDataSource database, NpgsqlConnection db,
        IConfiguration configuration, string source, NoticeReading notice, DocumentExtraction extraction, CancellationToken token)
    {
        var input = notice.Input;
        if (input.Subject is not { } holder || !holder.Contains(' '))
            return null;
        var history = await PositionRelationRepository.ReadAsync(db, source, "biographies:person:" + input.BiographyId,
            holder, notice.Approval, token);
        if (history.Length == 0)
            return null;
        if (history.Length > 20)
            return new(notice, history, [], Reason: "overflow");

        // A registered exception is already reviewed by the correction journal.
        var registered = PositionCorrections.Read(configuration, source, notice.Sha256);
        history = history.Where(p => !registered.Any(c => c.ObsoleteKey == p.RoleKey)).ToArray();
        if (history.Length == 0)
            return null;
        var proposals = notice.Facts.Where(f => !registered.Any(c => c.ReplacementKey == f.RoleKey))
            .OrderBy(f => f.RoleKey, StringComparer.Ordinal).ToArray();
        if (registered.Length != 0 && proposals.Length == 0)
            return null;
        var evidence = await BiographyPositionEvidence.ReadAsync(db, source, input, history, token);
        if (evidence is null)
            return new(notice, history, proposals, Reason: "evidence-unavailable");
        if (!evidence.Permitted(configuration, source))
            return new(notice, history, proposals, Reason: "transfer-pending", Retry: true);
        bool Allowed()
        {
            if (!BiographyCapture.Permitted(configuration, source, input) ||
                !evidence.Permitted(configuration, source))
                return false;
            using var connection = database.OpenConnection();
            return BiographyCaptureRepository.IsCurrentMember(connection, source, input.ArchiveSha256, notice.DocumentId);
        }

        var context = new PositionRelationContext(holder, input.Passages, evidence.Candidates,
            proposals.Select((p, index) => new PositionRelationProposal(index + 1, p.Title, p.Organization, p.Start, p.End)).ToArray());
        var approvals = evidence.Approvals;
        var binding = new JointDocumentBinding(source, notice.Approval, approvals, evidence.Observations);
        var evaluation = new BiographyPositionChanges(notice, history, proposals, binding, Evidence: evidence);
        try
        {
            var first = await extraction.ComparePositionsAsync(notice.Approval, context, approvals, false, Allowed, binding, token, evidence.PassageCounts);
            if (first.Attempt is null)
                return evaluation with { Reason = first.Outcome, Retry = true };
            // An interruption must not turn a contested amendment into an independent exercise.
            evaluation = evaluation with { First = first.Attempt, Assessments = PositionRelation.Check(context, first.Judgments, []) };
            var second = await extraction.ComparePositionsAsync(notice.Approval, context, approvals, true, Allowed, binding, token, evidence.PassageCounts);
            if (second.Attempt is null)
                return evaluation with { Reason = second.Outcome, Retry = true };
            return evaluation with
            {
                Second = second.Attempt,
                Assessments = PositionRelation.Check(context, first.Judgments, second.Judgments)
            };
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return evaluation with { Reason = "submission-unresolved", Retry = true };
        }
    }

    internal async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, IConfiguration configuration, ReadingAdapter adapter,
        List<BiographyFact> facts, List<BiographyCorrection> corrections, CancellationToken token)
    {
        var reason = Reason;
        if (reason is null)
        {
            // Earlier captures are not members of the current edition. Verify their
            // exact grants against the inputs whose digests the binding checks again.
            if (Evidence?.Permitted(configuration, adapter.Source) is not true || !await Binding!.IsAvailableAsync(db, tx, token) ||
                !await BiographyCaptureRepository.AnswersAvailableAsync(db, tx, Notice.DocumentId, First, Second, token))
                reason = "evidence-unavailable";
        }

        var judgments = Assessments ?? [];
        foreach (var n in Enumerable.Range(1, History.Length).Except(judgments.Select(j => j.Candidat)))
            await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, History[n - 1].ObservationId,
                n, null, First, Second, null, reason ?? "lecture absente", []), token);

        foreach (var item in judgments)
        {
            var prior = item.Candidat > 0 && item.Candidat <= History.Length ? History[item.Candidat - 1] : null;
            var proposal = item.Proposition is > 0 && item.Proposition <= Proposals.Length ? Proposals[item.Proposition.Value - 1] : null;
            var fields = item.Rectification is null ? [] : item.Premiere.Single().Jugement.Portee.Order(StringComparer.Ordinal).ToArray();
            var pending = reason ?? item.Motif ?? (item.Verdict is "incertitude" or "contradiction" ? item.Verdict : null);
            var id = await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior?.ObservationId, item.Candidat,
                item.Proposition, First, Second, item.Verdict, pending, fields), token);
            if (prior is not null && proposal is not null)
            {
                var disputed = item.Premiere.Concat(item.Seconde).Any(r =>
                    r.Motif is null && r.Jugement.Verdict is "rectification" or "contradiction");
                // A corroborated shorter repetition adds a citation to the decision
                // journal. Preserve the more precise exercise and its original proof.
                var repeated = pending is null && item.Verdict == "repetition" &&
                    BiographyPublication.Covers(prior.Start, proposal.Start) && BiographyPublication.Covers(prior.End, proposal.End) &&
                    (prior.Start != proposal.Start || prior.End != proposal.End);
                if (disputed || repeated)
                    facts.RemoveAll(f => f.DocumentId == Notice.DocumentId && f.RoleKey == proposal.RoleKey);
            }
            if (pending is not null || prior is null || item.Rectification is not { } change)
                continue;

            var citations = item.Premiere.Concat(item.Seconde).SelectMany(r => r.Jugement.Preuves).ToArray();
            var revised = BiographyReading.ReadFact(Notice.Document, Notice.Input, Notice.Input.Subject!, change.Fonction, change.Organisme,
                change.Debut, change.Fin, citations, Notice.Approval, First!.Value, Second!.Value, adapter);
            var reference = "urn:demotrack:position-relation:" + Digest(new
            {
                Previous = prior.RoleKey,
                Current = revised.RoleKey,
                Notice.Sha256,
                Fields = fields
            });
            var correction = new PositionCorrection(adapter.Source, Notice.Sha256, prior.RoleKey, revised.RoleKey, reference);
            corrections.Add(new(Notice.DocumentId, Notice.Sha256, correction, id));
            facts.Add(revised);
        }
    }
}
