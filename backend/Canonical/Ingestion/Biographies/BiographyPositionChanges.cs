using Demotrack.Canonical.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

// Resolve every batch of one notice together. A batch supplies evidence,
// never a publication decision of its own.
internal sealed record BiographyPositionChanges(NoticeReading Notice, BiographyFact[] Proposals,
    PositionRelationProposal[] Offered, BiographyPositionBatch[] Batches, bool PendingHistory)
{
    internal static async Task<BiographyPositionChanges?> CompareAsync(NpgsqlDataSource database, NpgsqlConnection db,
        IConfiguration configuration, string source, NoticeReading notice, DocumentExtraction extraction,
        bool pendingHistory, CancellationToken token)
    {
        var input = notice.Input;
        if (input.Subject is not { } holder || !holder.Contains(' '))
            return null;
        var history = await BiographyPublicationRepository.PriorPositionsAsync(db, source, NoticePersonKey(input.BiographyId),
            holder, notice.Approval, token);
        if (history.Length == 0)
            return null;

        // A registered exception is already reviewed by the correction journal.
        var registered = PositionCorrections.Read(configuration, source, notice.Sha256);
        history = history.Where(p => !registered.Any(c => c.ObsoleteKey == p.RoleKey)).ToArray();
        if (history.Length == 0)
            return null;
        var proposals = notice.Facts.Where(f => !registered.Any(c => c.ReplacementKey == f.RoleKey))
            .OrderBy(f => f.RoleKey, StringComparer.Ordinal).ToArray();
        if (registered.Length != 0 && proposals.Length == 0)
            return null;
        var offered = proposals.Select((p, index) => new PositionRelationProposal(index + 1, p.Title, p.Organization, p.Start, p.End)).ToArray();
        var questions = PositionAdmission.Questions(history, offered);
        var batches = new List<BiographyPositionBatch>();
        var offset = 0;
        foreach (var group in PositionAdmission.Batches(history, questions))
        {
            var batch = new BiographyPositionBatch(group, offset);
            batches.Add(pendingHistory && offered.Length == 0 ? batch with { Reason = "coverage-pending" } :
                questions.Length == 0 && offered.Length != 0 ? batch with { Reason = "overflow" } :
                await batch.ReadAsync(database, db, notice, configuration, source, extraction, questions, token));
            offset += group.Length;
        }
        return new(notice, proposals, offered, batches.ToArray(), pendingHistory);
    }

    private BiographyPositionBatch[] Resolve(BiographyPositionBatch[] batches)
    {
        var readings = batches.SelectMany(b => b.Assessments).ToArray();
        var unavailable = batches.SelectMany(b => b.Reason is not null ? b.History :
            PositionAdmission.Unreviewed(b.History, b.Offset, b.Assessments)).ToArray();
        return batches.Select(batch => batch with
        {
            Assessments = batch.Assessments.Select(item => PositionAdmission.Resolve(item, readings, unavailable, Offered, PendingHistory)).ToArray()
        }).ToArray();
    }

    internal IEnumerable<BiographyFact> Replacements(ReadingAdapter adapter) =>
        Resolve(Batches).Where(b => b.Reason is null).SelectMany(b => b.Assessments.Where(a => a.Rectification is not null)
            .Select(a => Replacement(adapter, b, a)));

    private BiographyFact Replacement(ReadingAdapter adapter, BiographyPositionBatch batch, PositionRelationAssessment item)
    {
        var change = item.Rectification!;
        var citations = item.Premiere.Concat(item.Seconde).SelectMany(r => r.Jugement.Preuves).ToArray();
        return BiographyReading.ReadFact(Notice.Document, Notice.Input, Notice.Input.Subject!, change.Fonction, change.Organisme,
            change.Debut, change.Fin, citations, Notice.Approval, item.FirstSupplement ?? batch.First!.Value,
            item.SecondSupplement ?? batch.Second!.Value, adapter);
    }

    internal async Task<bool> ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, IConfiguration configuration, ReadingAdapter adapter,
        List<BiographyFact> facts, List<BiographyCorrection> corrections,
        IReadOnlyDictionary<(long, string), BiographyFact> corroborated, CancellationToken token)
    {
        // Historical grants can lapse between comparison and publication.
        // Check every binding under the source lock before making any change.
        var checkedBatches = new List<BiographyPositionBatch>();
        foreach (var batch in Batches)
            checkedBatches.Add(await batch.RecheckAsync(db, tx, configuration, adapter.Source, Notice.DocumentId, token));

        var resolved = Resolve(checkedBatches.ToArray());
        var readings = checkedBatches.Where(b => b.Reason is null).SelectMany(b => b.Assessments).ToArray();
        var omitted = false;
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in resolved)
        {
            if (batch.Reason is null)
                omitted |= await PositionRelationRepository.RecordMissingAsync(db, tx, Notice.DocumentId, batch.History, batch.Offset,
                    readings, Offered, batch.First, batch.Second, token);
            await HoldProposalsAsync(db, tx, batch, held, token);
        }

        // Only globally arbitrated amendments can replace a held proposal.
        // No subsequent batch may remove it or reintroduce a contested one.
        facts.RemoveAll(f => f.DocumentId == Notice.DocumentId && held.Contains(f.RoleKey));
        foreach (var batch in resolved)
            await RecordAsync(db, tx, adapter, batch, facts, corrections, corroborated, token);
        return omitted || resolved.Any(b => b.Reason is not (null or "overflow" or "partial-review") ||
            b.Assessments.Any(item => item.Motif == "coverage-pending"));
    }

    private async Task HoldProposalsAsync(NpgsqlConnection db, NpgsqlTransaction tx, BiographyPositionBatch batch,
        HashSet<string> held, CancellationToken token)
    {
        for (var i = 0; i < batch.History.Length; i++)
        {
            var prior = batch.History[i];
            var n = batch.Offset + i + 1;
            var related = batch.Assessments.Where(j => j.Candidat == n).ToArray();
            var recorded = related.Length != 0;
            foreach (var proposal in Offered)
            {
                var assessment = related.FirstOrDefault(a => a.Premiere.Concat(a.Seconde).Any(r => r.Proposed?.Matches(proposal) == true))
                    ?? related.SingleOrDefault(a => a.Proposition == proposal.N);
                if (!PositionAdmission.Hold(prior, proposal, assessment, batch.Reason is null))
                    continue;
                held.Add(Proposals[proposal.N - 1].RoleKey);
                if (assessment is not null)
                    continue;
                await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior.ObservationId,
                    n, proposal.N, batch.First, batch.Second, null, batch.Reason ?? "lecture absente", []), token);
                recorded = true;
            }
            if (!recorded)
                await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior.ObservationId,
                    n, null, batch.First, batch.Second, null, batch.Reason ?? "lecture absente", []), token);
        }
    }

    private async Task RecordAsync(NpgsqlConnection db, NpgsqlTransaction tx, ReadingAdapter adapter, BiographyPositionBatch batch,
        List<BiographyFact> facts, List<BiographyCorrection> corrections,
        IReadOnlyDictionary<(long, string), BiographyFact> corroborated, CancellationToken token)
    {
        foreach (var item in batch.Assessments)
        {
            var prior = batch.Prior(item.Candidat);
            var fields = item.Rectification is null ? [] : item.Premiere.Single().Jugement.Portee.Order(StringComparer.Ordinal).ToArray();
            var pending = batch.Reason ?? item.Motif ?? (item.Verdict is "incertitude" or "contradiction" ? item.Verdict : null);
            var id = await PositionRelationRepository.RecordAsync(db, tx, new(Notice.DocumentId, prior?.ObservationId, item.Candidat,
                item.Proposition, item.FirstSupplement ?? batch.First, item.SecondSupplement ?? batch.Second, item.Verdict, pending, fields), token);
            if (pending is not null || prior is null || item.Rectification is null)
                continue;

            var revised = Replacement(adapter, batch, item);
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
