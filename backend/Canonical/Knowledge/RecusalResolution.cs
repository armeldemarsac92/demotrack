namespace Demotrack.Canonical.Knowledge;

// A verified original supplies the correspondence between NOR, legal text
// and numbered reference. Two bare numbers never establish this link.
internal sealed record RecusalActReference(long ProofId, string ActNumber, DateOnly SignedOn,
    string ReferenceKey, string ReferenceUrl, string? TextId = null, string? Nor = null,
    string? ArticleId = null, string? ExternalId = null)
{
    internal string? Cid => TextId ?? FromKey("cid:");
    private string? VerifiedNor => Nor ?? FromKey("nor:");
    private string? FromKey(string prefix) => ReferenceKey.StartsWith(prefix, StringComparison.Ordinal)
        ? ReferenceKey[prefix.Length..] : null;

    internal bool SameReference(RecusalActReference other) =>
        (ActNumber, SignedOn, ReferenceKey, ReferenceUrl, Cid, VerifiedNor, ArticleId) ==
        (other.ActNumber, other.SignedOn, other.ReferenceKey, other.ReferenceUrl, other.Cid, other.VerifiedNor, other.ArticleId);

    internal bool Contradicts(RecusalActReference other) => ActNumber != other.ActNumber || SignedOn != other.SignedOn ||
        (Cid is not null && other.Cid is not null && Cid != other.Cid) ||
        (VerifiedNor is not null && other.VerifiedNor is not null && VerifiedNor != other.VerifiedNor);

    internal bool Matches(RecusalActReference other)
    {
        if (Contradicts(other))
            return false;
        if (Cid is not null && Cid == other.Cid || VerifiedNor is not null && VerifiedNor == other.VerifiedNor)
            return true;
        if (ReferenceKey == "number:" + ActNumber && other.ArticleId is not null ||
            other.ReferenceKey == "number:" + ActNumber && ArticleId is not null)
            return true;
        if (ReferenceKey == "number:" + ActNumber)
            return ReferenceKey == other.ReferenceKey && ReferenceUrl.Length > 0 && ReferenceUrl == other.ReferenceUrl;
        return ReferenceKey.Length > 0 && ReferenceKey == other.ReferenceKey;
    }
}

internal sealed record RecusalWitness(Guid BatchId, RecusalActReference Act, bool HasScope, bool HasDate, bool HasTransfer);

internal sealed record RecusalResolution(string Id, RecusalWitness Primary, RecusalWitness[] Proofs, bool Disputed)
{
    // The register names the office. The original article, when present, supplies
    // the excerpt, scope and effective date together with its own locator.
    internal RecusalWitness Office => Proofs.Any(item => item.Act.ArticleId is null)
        ? Representative(Proofs.Where(item => item.Act.ArticleId is null)) : Primary;

    private static RecusalWitness Representative(IEnumerable<RecusalWitness> proofs) =>
        proofs.OrderByDescending(item => item.Act.ArticleId is not null)
            .ThenByDescending(item => item.HasScope && item.HasTransfer)
            .ThenByDescending(item => item.HasDate)
            .ThenBy(item => item.Act.ReferenceUrl, StringComparer.Ordinal)
            .ThenBy(item => item.Act.ExternalId, StringComparer.Ordinal)
            .ThenBy(item => item.BatchId).First();

    internal static RecusalResolution[] Resolve(IEnumerable<RecusalWitness> proofs)
    {
        var result = new List<RecusalResolution>();
        foreach (var dated in proofs.GroupBy(item => (item.Act.ActNumber, item.Act.SignedOn)))
        {
            var members = dated.ToArray();
            // An ambiguous pointer cannot bridge contradictory texts. Decide this
            // against all candidates before traversing the remaining references.
            var ambiguous = members.Where(item => Conflicting(members.Where(other => item.Act.Matches(other.Act))))
                .ToHashSet();
            var remaining = members.ToHashSet();
            while (remaining.Count > 0)
            {
                var group = new List<RecusalWitness> { remaining.First() };
                remaining.Remove(group[0]);
                for (var index = 0; index < group.Count; index++)
                {
                    var current = group[index];
                    var linked = remaining.Where(other => ambiguous.Contains(current)
                        ? current.Act.SameReference(other.Act)
                        : !ambiguous.Contains(other) && current.Act.Matches(other.Act)).ToArray();
                    remaining.ExceptWith(linked);
                    group.AddRange(linked);
                }

                if (Conflicting(group))
                    result.AddRange(group.Select(item => Create([item], true)));
                else
                    result.Add(Create(group.ToArray(), ambiguous.Contains(group[0])));
            }
        }

        return result.GroupBy(decision => decision.Id, StringComparer.Ordinal)
            .SelectMany(group => group.Count() == 1 ? group.AsEnumerable() :
                group.Select(item => item with { Id = StableKey(item.Proofs), Disputed = true })).ToArray();
    }

    private static RecusalResolution Create(RecusalWitness[] proofs, bool disputed)
    {
        var key = proofs.Select(item => item.Act.ExternalId)
            .Where(id => id is { Length: <= 200 } && id.StartsWith("recusals:", StringComparison.Ordinal) &&
                id.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-'))
            .Order(StringComparer.Ordinal).FirstOrDefault();
        return new(key ?? StableKey(proofs), Representative(proofs), proofs, disputed);
    }

    private static string StableKey(IEnumerable<RecusalWitness> proofs) =>
        "recusals:" + PreventionDocuments.Digest(proofs.Select(p => p.Act).Select(act => new
        {
            act.ActNumber,
            act.SignedOn,
            act.ReferenceKey,
            act.ReferenceUrl,
            act.Cid,
            act.Nor,
            act.ArticleId
        }).Distinct().OrderBy(item => item.ReferenceKey, StringComparer.Ordinal)
            .ThenBy(item => item.ReferenceUrl, StringComparer.Ordinal).ThenBy(item => item.Cid, StringComparer.Ordinal)
            .ThenBy(item => item.Nor, StringComparer.Ordinal).ThenBy(item => item.ArticleId, StringComparer.Ordinal));

    private static bool Conflicting(IEnumerable<RecusalWitness> candidates)
    {
        var items = candidates.ToArray();
        return items.Any(first => items.Any(second => first.Act.Contradicts(second.Act)));
    }

    internal IEnumerable<RecusalAlias> Aliases()
    {
        foreach (var target in Proofs.Where(item => item.Act.ProofId != 0))
        {
            foreach (var witness in Proofs)
            {
                if (witness.Act.ArticleId is { } article)
                    yield return Alias("observation", "recusals:" + article);
                if (witness.Act.Cid is { } cid)
                    yield return Alias("document", "document:" + cid);

                RecusalAlias Alias(string scope, string key) =>
                    new(Id, target.Act.ProofId, witness.BatchId, target.Act.ActNumber, scope, key);
            }
        }
    }
}

internal sealed record RecusalAlias(string MeasureId, long ObservationId, Guid WitnessBatchId,
    string ActNumber, string Scope, string ExternalId);
