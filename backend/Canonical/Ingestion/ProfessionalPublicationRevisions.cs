using System.Text.Json;
using Demotrack.Canonical.Knowledge;
using Npgsql;
using static Demotrack.Canonical.Ingestion.ProfessionalRevisionRepository;

namespace Demotrack.Canonical.Ingestion;

// A publication attests a role at a point in time. Its delivery date cannot tell us
// which edition corrects the other. Compare both directions before changing a role.
internal static class ProfessionalPublicationRevisions
{
    private sealed record Comparison(Statement[] Current, Statement[] History, int Offset, JointDocumentBinding Binding,
        DocumentExtraction.PositionComparison Result);

    private sealed record Correction(Statement Prior, Statement Replacement, long RelationId);

    private sealed record Selection(Statement[] Available, Statement[] Waiting, bool Complete)
    {
        internal bool Unchanged(Selection other) =>
            Available.SequenceEqual(other.Available) && Waiting.SequenceEqual(other.Waiting);
    }

    private sealed class Review
    {
        internal List<Correction> Corrections { get; } = [];
        internal HashSet<long> Held { get; } = [];
        internal bool Complete { get; set; } = true;

        // A missing direction can also be the only competing correction of
        // another edition. It cannot affect another holder in the publication.
        internal void Hold(Comparison comparison, bool retry)
        {
            if (retry)
                Complete = false;
            Held.UnionWith(comparison.Current.Concat(comparison.History).Select(s => s.ObservationId));
        }
    }

    internal static async Task<bool> ReviewAsync(NpgsqlConnection db, IConfiguration configuration, DocumentExtraction extraction,
        string source, string publicationKey, long documentId, CancellationToken token)
    {
        var selection = await ComparableAsync(db, null, configuration, source, publicationKey, documentId, token);
        var statements = selection.Available;
        if (statements.Length < 2 && !selection.Waiting.Any(s => s.PreviousId is not null))
            return selection.Complete;
        var captures = statements.DistinctBy(s => s.DocumentId).ToDictionary(s => s.DocumentId,
            s => JsonSerializer.Deserialize<ProfessionalPublication.Stored>(s.Json)!);
        bool Permitted(Statement statement, bool upload = false)
        {
            var input = captures[statement.DocumentId];
            var permission = DocumentTransfer.Find(configuration, ProfessionalPublication.Authorizations,
                input.GrantId, input.ArchiveSha256, publication: true);
            return permission is { MayPublish: true } && (!upload || permission.Online) && permission.Reference == input.Authorization &&
                permission.Destination == input.Destination;
        }

        var comparisons = await CompareAsync(statements, source, captures, extraction, Permitted, token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var latest = await ComparableAsync(db, tx, configuration, source, publicationKey, documentId, token);
        if (!selection.Unchanged(latest))
            return false;

        var review = new Review { Complete = latest.Complete };
        review.Held.UnionWith(latest.Waiting.Select(s => s.ObservationId));
        var verified = new List<Comparison>();
        foreach (var pair in comparisons)
        {
            if (pair.Result.Reason is not null || !pair.Current.Concat(pair.History).All(s => Permitted(s)) ||
                !await pair.Binding.IsAvailableAsync(db, tx, token) ||
                !await PositionRelationRepository.AnswersAvailableAsync(db, tx, pair.Current[0].DocumentId,
                    pair.Result.First, pair.Result.Second, token, pair.Result.Assessments))
                review.Hold(pair, retry: pair.Result.Reason != "partial-review");
            else
                verified.Add(pair);
        }

        await ResolveAsync(db, tx, verified, review, token);
        var reviewed = comparisons.SelectMany(c => c.Current).Concat(latest.Waiting)
            .DistinctBy(s => s.ObservationId).ToDictionary(s => s.ObservationId);
        await ApplyAsync(db, tx, reviewed, review, token);
        await tx.CommitAsync(token);
        return review.Complete;
    }

    private static async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, Dictionary<long, Statement> reviewed,
        Review review, CancellationToken token)
    {
        // Re-evaluate the whole set, including a target previously taken out of
        // the projection. Never undo a decision on the basis of missing evidence.
        var corrections = review.Corrections;
        var unique = corrections.Where(c => !review.Held.Contains(c.Replacement.ObservationId) &&
            !review.Held.Contains(c.Prior.ObservationId) && (c.Replacement.PreviousId is not { } prior || reviewed.ContainsKey(prior)) &&
            corrections.All(other => other == c || other.Prior != c.Prior && other.Replacement != c.Replacement &&
                other.Prior != c.Replacement && other.Replacement != c.Prior)).ToArray();
        var priorLinks = reviewed.Values.Where(s => s.PreviousId is { } prior && reviewed.ContainsKey(prior)).ToArray();
        var held = priorLinks.Where(s => review.Held.Contains(s.ObservationId) && !s.Suspended).ToArray();
        if (held.Length > 0)
            await PositionRelationRepository.SetSuspendedAsync(db, tx, held.Select(s => s.ObservationId).ToArray(), true, token);
        var former = priorLinks.Where(s => !review.Held.Contains(s.ObservationId) &&
            !unique.Any(c => c.Replacement == s && c.RelationId == s.RelationId)).ToArray();
        if (former.Length != 0)
            await ArchiveAsync(db, tx, former.Select(s => s.ObservationId).ToArray(), token);

        var changes = unique.Where(c => c.Replacement.RelationId != c.RelationId || c.Replacement.Suspended).ToArray();
        var resumed = changes.Where(c => c.Replacement.RelationId == c.RelationId).Select(c => c.Replacement.ObservationId).ToArray();
        if (resumed.Length > 0)
            await PositionRelationRepository.SetSuspendedAsync(db, tx, resumed, false, token);
        foreach (var change in changes.Where(c => c.Replacement.RelationId != c.RelationId))
            await PositionRelationRepository.LinkAsync(db, tx, change.Replacement.BatchId, change.Replacement.RoleKey,
                change.RelationId, token, independent: true);
        if (changes.Length != 0)
            await RetireAsync(db, tx, changes.Select(c => c.Prior.ObservationId).ToArray(),
                changes.Select(c => c.Prior.BatchId).Distinct().ToArray(), token);
        var restore = former.Concat(held).Select(s => reviewed[s.PreviousId!.Value])
            .Except(unique.Select(c => c.Prior)).Select(s => s.BatchId).Distinct().ToArray();
        if (restore.Length != 0)
            await IdentityProjection.RefreshPublishedAsync(db, tx, restore, token);
    }

    private static async Task<Selection> ComparableAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        IConfiguration configuration, string source, string publicationKey, long documentId, CancellationToken token)
    {
        var statements = await StatementsAsync(db, tx, source, publicationKey, token);
        if (statements.Length < 2)
            return new([], [], true);
        // A missing attribution can be another target of a correction, even in an older edition.
        var coverage = new PositionReviewCoverage();
        foreach (var edition in await PendingAsync(db, tx, statements[0].DocumentId, token))
        {
            var grant = DocumentTransfer.Find(configuration, ProfessionalPublication.Authorizations,
                edition.GrantId, edition.Sha256, publication: true);
            if (grant is not { MayPublish: true } || grant.Reference != edition.Authorization || grant.Destination != edition.Destination)
                continue;
            coverage.AwaitReading(edition.Holders as string[]);
        }
        if (coverage.Complete)
            return new(statements, [], true);

        // A withdrawn edition cannot resume a comparison. Keep the affected surviving
        // edition scheduled until the missing reading is received or withdrawn.
        var groups = statements.GroupBy(s => ProfessionalPublication.PendingKey(s.Holder)).ToArray();
        var blocked = groups.Any(g => !coverage.CanCompare(g.Key) && g.Any(s => s.DocumentId == documentId) &&
            g.Any(s => s.DocumentId != documentId));
        return new(groups.Where(g => coverage.CanCompare(g.Key)).SelectMany(g => g).ToArray(),
            groups.Where(g => !coverage.CanCompare(g.Key)).SelectMany(g => g).ToArray(), !blocked);
    }

    private static PositionRelationProposal[] Proposals(IEnumerable<Statement> statements) =>
        statements.Select((s, i) => new PositionRelationProposal(i + 1, s.Title, s.Organization, null, null)).ToArray();

    private static async Task<List<Comparison>> CompareAsync(Statement[] statements, string source,
        Dictionary<long, ProfessionalPublication.Stored> captures, DocumentExtraction extraction,
        Func<Statement, bool, bool> permitted, CancellationToken token)
    {
        List<Comparison> comparisons = [];
        foreach (var holder in statements.GroupBy(s => s.Holder, StringComparer.OrdinalIgnoreCase))
        {
            var pieces = holder.GroupBy(s => s.DocumentId).ToArray();
            if (pieces.Length < 2 || pieces.Any(p => p.Select(s => s.PersonKey).Distinct().Skip(1).Any()))
                continue;
            foreach (var piece in pieces)
            {
                var current = piece.First();
                var history = holder.Where(s => s.Sha256 != current.Sha256).ToArray();
                if (history.Length == 0)
                    continue;
                var proposed = Proposals(piece);
                var byId = history.ToDictionary(s => s.ObservationId);
                var all = history.Select(s => s.Role).ToArray();
                var questions = PositionAdmission.Questions(all, proposed);
                if (questions.Length == 0)
                    continue;
                var offset = 0;
                foreach (var batch in PositionAdmission.Batches(all, questions))
                {
                    var previous = batch.Select(p => byId[p.ObservationId]).ToArray();
                    var approvals = previous.Select(p => p.Approval).ToArray();
                    var binding = new JointDocumentBinding(source, current.Approval, approvals, previous.Select(p => p.ObservationId).ToArray());
                    var candidates = previous.Select((s, i) => new PositionRelationCandidate(offset + i + 1,
                        s.Title, s.Organization, null, null, captures[s.DocumentId].Passages)
                    { Titles = [] }).ToArray();
                    var context = new PositionRelationContext(current.Holder, captures[current.DocumentId].Passages,
                        candidates, questions)
                    { SamePublication = true };
                    bool Allowed() => permitted(current, false) && previous.All(p => permitted(p, false));
                    var reader = extraction.ForTransfer(permitted(current, true) && previous.All(p => permitted(p, true)));
                    var result = await reader.ReviewPositionsAsync(current.Approval, context, approvals, Allowed, binding, token);
                    comparisons.Add(new(piece.ToArray(), previous, offset, binding, result));
                    offset += batch.Length;
                }
            }
        }
        return comparisons;
    }

    private static async Task ResolveAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<Comparison> comparisons, Review review, CancellationToken token)
    {
        var failed = review.Held.ToHashSet();
        foreach (var group in comparisons.GroupBy(c => (c.Current[0].DocumentId, c.Current[0].PersonKey)))
        {
            // A failed batch has no verified answers. Its absence must not
            // renumber the candidates of the following batches.
            if (group.First().Current.Any(s => failed.Contains(s.ObservationId)))
                continue;
            var history = group.SelectMany(c => c.History).ToArray();
            var assessments = group.SelectMany(c => c.Result.Assessments).ToArray();
            var unavailable = new List<PriorPosition>();
            var retry = false;
            foreach (var pair in group)
            {
                var roles = pair.History.Select(s => s.Role).ToArray();
                var answers = pair.Result.Assessments;
                unavailable.AddRange(PositionAdmission.Unreviewed(roles, pair.Offset, answers));
                retry |= await PositionRelationRepository.RecordMissingAsync(db, tx, pair.Current[0].DocumentId,
                    roles, pair.Offset, answers, pair.Result.First, pair.Result.Second, token);
            }
            if (unavailable.Count > 0)
            {
                foreach (var pair in group)
                    review.Hold(pair, retry);
            }
            else
            {
                foreach (var (index, replacement) in group.First().Current.Index())
                {
                    if (replacement.PreviousId is not { } prior)
                        continue;
                    var target = Array.FindIndex(history, p => p.ObservationId == prior) + 1;
                    if (!assessments.Any(a => a.Candidat == target && (a.Proposition is null || a.Proposition == index + 1) &&
                        PositionAdmission.Conclusive(a)))
                        review.Held.Add(replacement.ObservationId);
                }
            }
            var proposals = Proposals(group.First().Current);
            var missing = unavailable.ToArray();
            foreach (var pair in group)
            {
                var current = pair.Current;
                foreach (var assessment in pair.Result.Assessments)
                {
                    var item = PositionAdmission.Resolve(assessment, assessments, missing, proposals);
                    var previous = item.Candidat > pair.Offset && item.Candidat <= pair.Offset + pair.History.Length
                        ? pair.History[item.Candidat - pair.Offset - 1] : null;
                    var changed = item.Rectification is null ? [] : item.Premiere.Single().Jugement.Portee.Order(StringComparer.Ordinal).ToArray();
                    var id = await PositionRelationRepository.RecordAsync(db, tx, new(current[0].DocumentId, previous?.ObservationId,
                        item.Candidat, item.Proposition, item.FirstSupplement ?? pair.Result.First,
                        item.SecondSupplement ?? pair.Result.Second, item.Verdict, item.Motif, changed), token);
                    if (previous is not null && item.Rectification is not null && item.Proposition is { } n && n > 0 && n <= current.Length)
                        review.Corrections.Add(new(previous, current[n - 1], id));
                }
            }
        }
    }
}
