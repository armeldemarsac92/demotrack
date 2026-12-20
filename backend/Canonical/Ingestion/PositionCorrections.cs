namespace Demotrack.Canonical.Ingestion;

// A correction names both episodes and the edition that attests the replacement.
// A passage number, a missing row or an amended document cannot do that on its own.
internal static class PositionCorrections
{
    internal static PositionCorrection[] Read(IConfiguration configuration, string source, string? sha256 = null) =>
        configuration.GetSection("Canonical:PositionCorrections").GetChildren()
            .Where(item => item["Source"] == source && (sha256 is null || item["DocumentSha256"] == sha256))
            .Select(item => new PositionCorrection(source, item["DocumentSha256"] ?? "", item["ObsoleteKey"] ?? "",
                item["ReplacementKey"] ?? "", item["Reference"] ?? ""))
            .Distinct().ToArray();

    internal static void Validate(string source, string sha256, PositionCorrection[] corrections, IEnumerable<string> incoming)
    {
        var received = incoming.ToHashSet(StringComparer.Ordinal);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var correction in corrections)
            if (InvalidReason(source, sha256, correction, received, !replaced.Add(correction.ObsoleteKey)) is not null)
                throw new InvalidDataException("Le rectificatif doit identifier une fonction remplacée et son remplacement attesté.");
    }

    internal static string? InvalidReason(string source, string sha256, PositionCorrection correction, HashSet<string> received, bool ambiguous)
    {
        if (correction.Source != source || correction.DocumentSha256 != sha256 ||
            string.IsNullOrWhiteSpace(correction.Reference) || string.IsNullOrWhiteSpace(correction.ObsoleteKey) ||
            string.IsNullOrWhiteSpace(correction.ReplacementKey))
            return "invalid-reference";
        if (ambiguous || received.Contains(correction.ObsoleteKey))
            return "ambiguous-correction";
        return received.Contains(correction.ReplacementKey) ? null : "replacement-unverified";
    }

    // Withdrawal of an episode follows every cited change of key, even when
    // the replacement was already restricted on its first admission.
    internal static ObservationSnapshot BindWithdrawals(ObservationSnapshot input, IEnumerable<PositionCorrection> changes)
    {
        var prior = changes.ToLookup(c => c.ReplacementKey, c => c.ObsoleteKey, StringComparer.Ordinal);
        if (prior.Count == 0)
            return input;
        return input with { Observations = input.Observations.Select(Bind).ToArray() };

        Observation Bind(Observation item)
        {
            var proof = item.Evidence;
            if (item is not PositionObservation || !prior.Contains(proof.ExternalId))
                return item;
            var seen = new HashSet<string>(StringComparer.Ordinal) { proof.ExternalId };
            var keys = new Stack<string>(prior[proof.ExternalId]);
            while (keys.TryPop(out var key))
                if (seen.Add(key))
                    foreach (var old in prior[key])
                        keys.Push(old);
            seen.Remove(proof.ExternalId);
            seen.UnionWith(proof.WithdrawalAliases ?? []);
            return item with { Evidence = proof with { WithdrawalAliases = [.. seen] } };
        }
    }
}
