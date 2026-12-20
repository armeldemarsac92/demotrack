using Demotrack.Canonical.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

// Prepare the comparison outside the publication transaction. A lost comparison
// cannot invalidate the independent exercises found in this or another notice.
internal sealed record BiographyPositionChanges(NoticeReading Notice, PriorPosition[] History, BiographyFact[] Proposals,
    int Offset, PositionRelationProposal[] Offered,
    JointDocumentBinding? Binding = null, Guid? First = null, Guid? Second = null, PositionRelationAssessment[]? Assessments = null,
    string? Reason = null, bool Retry = false, BiographyPositionEvidence? Evidence = null)
{
    internal static async Task<BiographyPositionChanges[]> CompareAsync(NpgsqlDataSource database, NpgsqlConnection db,
        IConfiguration configuration, string source, NoticeReading notice, DocumentExtraction extraction, CancellationToken token)
    {
        var input = notice.Input;
        if (input.Subject is not { } holder || !holder.Contains(' '))
            return [];
        var history = await BiographyPublicationRepository.PriorPositionsAsync(db, source, NoticePersonKey(input.BiographyId),
            holder, notice.Approval, token);
        if (history.Length == 0)
            return [];

        // A registered exception is already reviewed by the correction journal.
        var registered = PositionCorrections.Read(configuration, source, notice.Sha256);
        history = history.Where(p => !registered.Any(c => c.ObsoleteKey == p.RoleKey)).ToArray();
        if (history.Length == 0)
            return [];
        var proposals = notice.Facts.Where(f => !registered.Any(c => c.ReplacementKey == f.RoleKey))
            .OrderBy(f => f.RoleKey, StringComparer.Ordinal).ToArray();
        if (registered.Length != 0 && proposals.Length == 0)
            return [];
        var offered = proposals.Select((p, index) => new PositionRelationProposal(index + 1, p.Title, p.Organization, p.Start, p.End)).ToArray();
        var questions = PositionAdmission.Questions(history, offered);
        var batches = new List<BiographyPositionChanges>();
        var offset = 0;
        foreach (var group in PositionAdmission.Batches(history, questions))
        {
            var batch = new BiographyPositionChanges(notice, group, proposals, offset, offered);
            batches.Add(questions.Length == 0 && offered.Length != 0 ? batch with { Reason = "overflow" } :
                await batch.ReadAsync(database, db, configuration, source, extraction, questions, token));
            offset += group.Length;
        }
        // A single designation or proposal may be disputed across two batches.
        var assessments = PositionRelation.Arbitrate(batches.SelectMany(b => b.Assessments ?? []).ToArray());
        var index = 0;
        for (var i = 0; i < batches.Count; i++)
        {
            var count = batches[i].Assessments?.Length ?? 0;
            batches[i] = batches[i] with { Assessments = assessments[index..(index + count)] };
            index += count;
        }
        return batches.ToArray();
    }

    private async Task<BiographyPositionChanges> ReadAsync(NpgsqlDataSource database, NpgsqlConnection db,
        IConfiguration configuration, string source, DocumentExtraction extraction, PositionRelationProposal[] questions, CancellationToken token)
    {
        var input = Notice.Input;
        var evidence = await BiographyPositionEvidence.ReadAsync(db, source, input, History, token);
        if (evidence is null)
            return this with { Reason = "evidence-unavailable", Retry = true };
        if (!evidence.Permitted(configuration, source))
            return this with { Reason = "transfer-pending", Retry = true };
        bool Allowed()
        {
            if (!BiographyCapture.Permitted(configuration, source, input) ||
                !evidence.Permitted(configuration, source))
                return false;
            using var connection = database.OpenConnection();
            return BiographyCaptureRepository.IsCurrentMember(connection, source, input.ArchiveSha256, Notice.DocumentId);
        }

        var candidates = evidence.Candidates.Select(c => c with { N = c.N + Offset }).ToArray();
        var context = new PositionRelationContext(input.Subject!, input.Passages, candidates, questions);
        var approvals = evidence.Approvals;
        var binding = new JointDocumentBinding(source, Notice.Approval, approvals, evidence.Observations);
        var evaluation = this with { Binding = binding, Evidence = evidence };
        try
        {
            var first = await extraction.ComparePositionsAsync(Notice.Approval, context, approvals, false, Allowed, binding, token, evidence.PassageCounts);
            if (first.Attempt is null)
                return evaluation with { Reason = first.Outcome, Retry = true };
            // An interruption must not turn a contested amendment into an independent exercise.
            evaluation = evaluation with { First = first.Attempt, Assessments = PositionRelation.Check(context, first.Judgments, []) };
            var second = await extraction.ComparePositionsAsync(Notice.Approval, context, approvals, true, Allowed, binding, token, evidence.PassageCounts);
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

    internal IEnumerable<BiographyFact> Replacements(ReadingAdapter adapter) =>
        (Assessments ?? []).Where(a => a.Rectification is not null).Select(a => Replacement(adapter, a));

    private BiographyFact Replacement(ReadingAdapter adapter, PositionRelationAssessment item)
    {
        var change = item.Rectification!;
        var citations = item.Premiere.Concat(item.Seconde).SelectMany(r => r.Jugement.Preuves).ToArray();
        return BiographyReading.ReadFact(Notice.Document, Notice.Input, Notice.Input.Subject!, change.Fonction, change.Organisme,
            change.Debut, change.Fin, citations, Notice.Approval, First!.Value, Second!.Value, adapter);
    }

    internal async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, IConfiguration configuration, ReadingAdapter adapter,
        List<BiographyFact> facts, List<BiographyCorrection> corrections,
        IReadOnlyDictionary<(long, string), BiographyFact> corroborated, CancellationToken token)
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
        for (var i = 0; i < History.Length; i++)
        {
            var prior = History[i];
            var n = Offset + i + 1;
            var related = judgments.Where(j => j.Candidat == n).ToArray();
            var recorded = related.Length != 0;
            foreach (var proposal in Offered)
            {
                var assessment = related.SingleOrDefault(a => a.Proposition == proposal.N);
                if (!PositionAdmission.Hold(prior, proposal, assessment, reason is null))
                    continue;
                var key = Proposals[proposal.N - 1].RoleKey;
                facts.RemoveAll(f => f.DocumentId == Notice.DocumentId && f.RoleKey == key);
                if (assessment is not null)
                    continue;
                await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior.ObservationId,
                    n, proposal.N, First, Second, null, reason ?? "lecture absente", []), token);
                recorded = true;
            }
            if (!recorded)
                await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior.ObservationId,
                    n, null, First, Second, null, reason ?? "lecture absente", []), token);
        }

        foreach (var item in judgments)
        {
            var prior = item.Candidat > Offset && item.Candidat <= Offset + History.Length ? History[item.Candidat - Offset - 1] : null;
            var fields = item.Rectification is null ? [] : item.Premiere.Single().Jugement.Portee.Order(StringComparer.Ordinal).ToArray();
            var pending = reason ?? item.Motif ?? (item.Verdict is "incertitude" or "contradiction" ? item.Verdict : null);
            var id = await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior?.ObservationId, item.Candidat,
                item.Proposition, First, Second, item.Verdict, pending, fields), token);
            if (pending is not null || prior is null || item.Rectification is null)
                continue;

            var revised = Replacement(adapter, item);
            var support = corroborated[(Notice.DocumentId, revised.RoleKey)];
            revised = revised with
            {
                Attestation = support.Attestation,
                PriorObservationId = support.PriorObservationId,
                PriorAttestationDigest = support.PriorAttestationDigest
            };
            facts.RemoveAll(f => f.DocumentId == Notice.DocumentId && f.RoleKey == revised.RoleKey);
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
