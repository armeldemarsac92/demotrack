using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class DocumentCitations
{
    internal sealed record Proof(Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId,
        string ReferenceId)
    {
        internal Proof Reverse() => new(SubjectId, ClaimantId, DecisionObservationId, ClaimObservationId, ReferenceId);
    }

    internal sealed record Candidate(long ClaimObservationId, long DecisionObservationId,
        string ReferenceId, Array EarlierHolders, Array LaterHolders)
    {
        internal Proof? Resolve(IReadOnlyDictionary<Guid, Guid?> roots)
        {
            if (Holder(EarlierHolders) is not { } claimant || Holder(LaterHolders) is not { } subject ||
                claimant == subject)
                return null;

            return new Proof(claimant, subject, ClaimObservationId, DecisionObservationId, ReferenceId);

            Guid? Holder(Array holders)
            {
                var witnesses = holders.Cast<Guid>().ToArray();
                // A sole holder keeps its own direction and any competing anchor
                // remains a veto. Collapse witnesses only onto a holder of the act.
                if (witnesses.Length == 1)
                    return witnesses[0];
                var representatives = witnesses.Select(id => roots[id]).Distinct().ToArray();
                return representatives.Length == 1 && representatives[0] is { } root && witnesses.Contains(root)
                    ? root : null;
            }
        }
    }

    internal static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ProjectionChange change, string operation, CancellationToken token)
    {
        var affected = await new CitationDependencies(connection, transaction).LockAsync(change, token);
        if (affected.Length == 0)
            return;

        var repository = new CitationRepository(connection, transaction, affected, token);
        var candidates = await repository.CandidatesAsync();
        var confirmed = await repository.ConfirmedAsync();
        var rebuilding = operation == "rebuild_repair";
        if (candidates.Count == 0 && confirmed.Count == 0 && rebuilding)
            return;

        var ids = candidates.SelectMany(p => p.EarlierHolders.Cast<Guid>().Concat(p.LaterHolders.Cast<Guid>())).Distinct().ToArray();
        var anchors = await repository.AnchorsAsync(ids);
        var additionalRoots = anchors.Select(pair => pair.Root).Except(ids).ToArray();
        if (additionalRoots.Length > 0)
            anchors.UnionWith(await repository.AnchorsAsync(additionalRoots));

        // A holder can be attested several times. A citation cannot supply
        // the independent anchor used to determine how many holders exist.
        var roots = ids.ToDictionary(id => id, id => IndependentRoot(id, anchors));
        var proofs = candidates.Select(candidate => candidate.Resolve(roots)).OfType<Proof>().ToHashSet();
        var current = Orient(proofs, confirmed, anchors);
        var confirmedPieces = confirmed.Select(Pieces).ToHashSet();
        var links = current.Select(p => (p.ClaimantId, p.SubjectId)).Concat(anchors).ToHashSet();
        var decisions = current.Where(p => !rebuilding || confirmedPieces.Contains(Pieces(p)))
            .Select(p => new IdentityDecision(p.ClaimantId, p.SubjectId, p.ClaimObservationId, p.DecisionObservationId,
                p.ReferenceId, Conflicts(p, links) ? "ambiguous" : "confirmed"));
        await new IdentityDecisionRepository(connection, transaction).SaveAsync(
            "named_document_citation", affected, decisions, operation, token, rebuilding);
    }

    private static Guid? IndependentRoot(Guid id, HashSet<(Guid Root, Guid Alias)> anchors)
    {
        var roots = anchors.Where(pair => pair.Alias == id).Select(pair => pair.Root).Distinct().ToArray();
        if (roots.Length == 0)
            return id;
        if (roots.Length != 1 || anchors.Any(pair => pair.Root == id || pair.Alias == roots[0]))
            return null;
        return roots[0];
    }

    private static (long Claim, long Decision) Pieces(Proof proof) =>
        (proof.ClaimObservationId, proof.DecisionObservationId);

    // A replay must keep the original direction when the very same citation survives,
    // including the case where the independently established representative changes.
    private static HashSet<Proof> Orient(HashSet<Proof> proofs, HashSet<Proof> confirmed, HashSet<(Guid, Guid)> anchors)
    {
        var roots = anchors.Select(pair => pair.Item1).ToHashSet();
        var pieces = confirmed.Select(Pieces).ToHashSet();
        return proofs.Select(proof =>
        {
            if (pieces.Contains(Pieces(proof)))
                return proof;
            var reverse = proof.Reverse();
            return pieces.Contains(Pieces(reverse)) || roots.Contains(proof.SubjectId) && !roots.Contains(proof.ClaimantId)
                ? reverse : proof;
        }).ToHashSet();
    }

    internal static bool Conflicts(Proof proof, IEnumerable<(Guid Root, Guid Alias)> links) =>
        links.Any(link => link.Alias == proof.ClaimantId || link.Root == proof.SubjectId ||
            link.Alias == proof.SubjectId && link.Root != proof.ClaimantId);
}
