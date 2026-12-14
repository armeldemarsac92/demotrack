namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionVerification(int Index, int[] Passages, string Nature, string Title, string Organization,
    string? StartsOn = null, string? EndsOn = null, string? Replaces = null, string[]? Aliases = null)
{
    internal bool Matches(string holder, string assertionKind, IReadOnlyList<NormalizedFact> facts,
        IReadOnlyList<RawFact> raw, IReadOnlyList<string> passages)
    {
        if (Index <= 0 || Index > facts.Count || Passages is not { Length: > 0 } ||
            string.IsNullOrWhiteSpace(holder) || string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Organization))
            return false;

        var proposed = facts[Index - 1];
        if (proposed.N <= 0 || proposed.N > raw.Count || proposed.Nature != Nature || proposed.Modalite != "affirme")
            return false;

        var citations = raw[proposed.N - 1].Citations;
        var approvedPassages = Passages.ToHashSet();
        if (approvedPassages.Count != Passages.Length || citations is not { Length: > 0 } ||
            citations.Any(c => c is null || c.Passage <= 0 || c.Passage > passages.Count ||
                string.IsNullOrWhiteSpace(c.Quote) || !passages[c.Passage - 1].Contains(c.Quote, StringComparison.Ordinal)) ||
            !approvedPassages.SetEquals(citations.Select(c => c.Passage)))
            return false;

        var fact = DocumentNormalization.Check([proposed], raw).Single();
        if (fact.Titulaire != holder || fact.Fonction != Title || fact.Organisme != Organization)
            return false;

        return assertionKind switch
        {
            "official_decision" => fact.Nature == "nomination" && MatchesDay(StartsOn, fact.Date) && EndsOn is null,
            "assertion" or "official_record" => fact.Nature == "exercice" && MatchesPeriod(fact),
            "declaration" => fact.Nature is "declaration" or "exercice" && MatchesPeriod(fact),
            _ => false
        };
    }

    private bool MatchesPeriod(NormalizedFact fact) =>
        MatchesDay(StartsOn, fact.Debut) && MatchesDay(EndsOn, fact.Fin) &&
        (StartsOn is null || EndsOn is null || string.CompareOrdinal(StartsOn, EndsOn) <= 0);

    private static bool MatchesDay(string? approved, CitedDate? cited) =>
        approved is null || approved.Length == 10 && approved == cited?.Valeur;
}
