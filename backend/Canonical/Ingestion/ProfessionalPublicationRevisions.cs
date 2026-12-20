using System.Text.Json;
using Demotrack.Canonical.Knowledge;
using Npgsql;
using static Demotrack.Canonical.Ingestion.ProfessionalRevisionRepository;

namespace Demotrack.Canonical.Ingestion;

// A publication attests a role at a point in time. Its delivery date cannot tell us
// which edition corrects the other. Compare both directions before changing a role.
internal static class ProfessionalPublicationRevisions
{
    private sealed record Comparison(Statement[] Current, Statement[] History, JointDocumentBinding Binding,
        DocumentExtraction.PositionComparison Result);

    private sealed record Correction(Statement Prior, Statement Replacement, long RelationId);

    internal static async Task<bool> ReviewAsync(NpgsqlConnection db, IConfiguration configuration, DocumentExtraction extraction,
        string source, string publicationKey, long documentId, CancellationToken token)
    {
        var (statements, complete) = await ComparableAsync(db, null, configuration, source, publicationKey, documentId, token);
        if (statements.Length < 2)
            return complete;
        var captures = statements.DistinctBy(s => s.DocumentId).ToDictionary(s => s.DocumentId,
            s => JsonSerializer.Deserialize<ProfessionalPublication.Stored>(s.Json)!);
        bool Permitted(Statement statement)
        {
            var input = captures[statement.DocumentId];
            var permission = DocumentTransfer.Find(configuration, ProfessionalPublication.Authorizations,
                input.GrantId, input.ArchiveSha256, publication: true);
            return permission is { MayPublish: true } && permission.Reference == input.Authorization &&
                permission.Destination == input.Destination;
        }

        var comparisons = await CompareAsync(statements, source, captures, extraction, Permitted, token);
        if (comparisons is null)
            return false;
        if (comparisons.Count == 0)
            return complete;
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var (currentStatements, finished) = await ComparableAsync(db, tx, configuration, source, publicationKey, documentId, token);
        if (!statements.SequenceEqual(currentStatements) || !statements.All(Permitted))
            return false;
        foreach (var pair in comparisons)
            if (!await pair.Binding.IsAvailableAsync(db, tx, token) ||
                !await PositionRelationRepository.AnswersAvailableAsync(db, tx, pair.Current[0].DocumentId,
                    pair.Result.First, pair.Result.Second, token))
                return false;

        var corrections = await ResolveAsync(db, tx, comparisons, token);
        await ApplyAsync(db, tx, comparisons, corrections, token);
        await tx.CommitAsync(token);
        return finished;
    }

    private static async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction tx, List<Comparison> comparisons,
        List<Correction> corrections, CancellationToken token)
    {
        // Re-evaluate the whole set, including a target previously taken out of
        // the projection. Never undo a decision on the basis of missing evidence.
        var reviewed = comparisons.SelectMany(c => c.Current).DistinctBy(s => s.ObservationId).ToDictionary(s => s.ObservationId);
        var unique = corrections.Where(c => (c.Replacement.PreviousId is not { } prior || reviewed.ContainsKey(prior)) &&
            corrections.All(other => other == c || other.Prior != c.Prior && other.Replacement != c.Replacement &&
                other.Prior != c.Replacement && other.Replacement != c.Prior)).ToArray();
        var former = reviewed.Values.Where(s => s.PreviousId is { } prior && reviewed.ContainsKey(prior) &&
            !unique.Any(c => c.Replacement == s && c.RelationId == s.RelationId)).ToArray();
        if (former.Length != 0)
            await ArchiveAsync(db, tx, former.Select(s => s.ObservationId).ToArray(), token);

        var changes = unique.Where(c => c.Replacement.RelationId != c.RelationId).ToArray();
        foreach (var change in changes)
            await PositionRelationRepository.LinkAsync(db, tx, change.Replacement.BatchId, change.Replacement.RoleKey,
                change.RelationId, token, independent: true);
        if (changes.Length != 0)
            await RetireAsync(db, tx, changes.Select(c => c.Prior.ObservationId).ToArray(),
                changes.Select(c => c.Prior.BatchId).Distinct().ToArray(), token);
        var restore = former.Select(s => reviewed[s.PreviousId!.Value])
            .Except(unique.Select(c => c.Prior)).Select(s => s.BatchId).Distinct().ToArray();
        if (restore.Length != 0)
            await IdentityProjection.RefreshPublishedAsync(db, tx, restore, token);
    }

    private static async Task<(Statement[] Comparable, bool Complete)> ComparableAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        IConfiguration configuration, string source, string publicationKey, long documentId, CancellationToken token)
    {
        var statements = await StatementsAsync(db, tx, source, publicationKey, token);
        if (statements.Length < 2)
            return ([], true);
        // A missing attribution can be another target of a correction, even in an older edition.
        HashSet<string> pending = new(StringComparer.Ordinal);
        foreach (var edition in await PendingAsync(db, tx, statements[0].DocumentId, token))
        {
            var grant = DocumentTransfer.Find(configuration, ProfessionalPublication.Authorizations,
                edition.GrantId, edition.Sha256, publication: true);
            if (grant is not { MayPublish: true } || grant.Reference != edition.Authorization || grant.Destination != edition.Destination)
                continue;
            if (edition.Holders is not string[] holders)
                return ([], false);
            pending.UnionWith(holders);
        }
        if (pending.Count == 0)
            return (statements, true);

        // A withdrawn edition cannot resume a comparison. Keep the affected surviving
        // edition scheduled until the missing reading is received or withdrawn.
        var groups = statements.GroupBy(s => ProfessionalPublication.PendingKey(s.Holder)).ToArray();
        var blocked = groups.Any(g => pending.Contains(g.Key) && g.Any(s => s.DocumentId == documentId) &&
            g.Any(s => s.DocumentId != documentId));
        return (groups.Where(g => !pending.Contains(g.Key)).SelectMany(g => g).ToArray(), !blocked);
    }

    private static PositionRelationProposal[] Proposals(IEnumerable<Statement> statements) =>
        statements.Select((s, i) => new PositionRelationProposal(i + 1, s.Title, s.Organization, null, null)).ToArray();

    private static async Task<List<Comparison>?> CompareAsync(Statement[] statements, string source,
        Dictionary<long, ProfessionalPublication.Stored> captures, DocumentExtraction extraction,
        Func<Statement, bool> permitted, CancellationToken token)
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
                    bool Allowed() => permitted(current) && previous.All(permitted);
                    var result = await extraction.ReviewPositionsAsync(current.Approval, context, approvals, Allowed, binding, token);
                    if (result.Reason is not null)
                        return null;
                    comparisons.Add(new(piece.ToArray(), previous, binding, result));
                    offset += batch.Length;
                }
            }
        }
        return comparisons;
    }

    private static async Task<List<Correction>> ResolveAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<Comparison> comparisons, CancellationToken token)
    {
        var corrections = new List<Correction>();
        foreach (var group in comparisons.GroupBy(c => (c.Current[0].DocumentId, c.Current[0].PersonKey)))
        {
            var history = group.SelectMany(c => c.History).ToArray();
            var assessments = group.SelectMany(c => c.Result.Assessments).ToArray();
            var unavailable = PositionAdmission.Unreviewed(history.Select(s => s.Role).ToArray(), 0, assessments).ToArray();
            foreach (var pair in group)
            {
                var current = pair.Current;
                var proposals = Proposals(current);
                foreach (var assessment in pair.Result.Assessments)
                {
                    var item = PositionAdmission.Resolve(assessment, assessments, unavailable, proposals);
                    var previous = item.Candidat > 0 && item.Candidat <= history.Length ? history[item.Candidat - 1] : null;
                    var changed = item.Rectification is null ? [] : item.Premiere.Single().Jugement.Portee.Order(StringComparer.Ordinal).ToArray();
                    var id = await PositionRelationRepository.RecordAsync(db, tx, new(current[0].DocumentId, previous?.ObservationId,
                        item.Candidat, item.Proposition, pair.Result.First, pair.Result.Second, item.Verdict, item.Motif, changed), token);
                    if (previous is not null && item.Rectification is not null && item.Proposition is { } n && n > 0 && n <= current.Length)
                        corrections.Add(new(previous, current[n - 1], id));
                }
            }
        }

        return corrections;
    }
}
