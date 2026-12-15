namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionVerification(int Index, int[] Passages, string Nature, string Title, string? Organization,
    string? StartsOn = null, string? EndsOn = null, string? Replaces = null, string[]? Aliases = null,
    string? PositionKind = null)
{
    internal string? AdditionalField { get; init; }

    internal bool Matches(string holder, string assertionKind, IReadOnlyList<NormalizedFact> facts,
        IReadOnlyList<RawFact> raw, IReadOnlyList<string> passages, bool verifiedDeclarant = false)
    {
        var declared = assertionKind == "declaration";
        if (Index <= 0 || Index > facts.Count || Passages is not { Length: > 0 } ||
            string.IsNullOrWhiteSpace(holder) || string.IsNullOrWhiteSpace(Title) ||
            (Organization is null ? !declared && assertionKind != "hearing_list" : string.IsNullOrWhiteSpace(Organization)))
            return false;

        var proposed = facts[Index - 1];
        if (proposed.N <= 0 || proposed.N > raw.Count || proposed.Nature != Nature || proposed.Modalite != "affirme")
            return false;

        var citations = proposed.Citations(raw);
        var approvedPassages = Passages.ToHashSet();
        if (approvedPassages.Count != Passages.Length || citations is not { Length: > 0 } ||
            citations.Any(c => c is null || c.Passage <= 0 || c.Passage > passages.Count ||
                string.IsNullOrWhiteSpace(c.Quote) || !passages[c.Passage - 1].Contains(c.Quote, StringComparison.Ordinal)) ||
            !approvedPassages.SetEquals(citations.Select(c => c.Passage)))
            return false;

        var fact = DocumentNormalization.Check([proposed], raw).Single();
        var attachedEmployer = declared && verifiedDeclarant && AdditionalField is not null &&
            fact.Organisme is null && passages.Count == 2 && Organization == passages[1];
        if (fact.Fonction != Title || fact.Organisme != Organization && !attachedEmployer ||
            fact.Titulaire != holder && !(declared && verifiedDeclarant && fact.Titulaire is null))
            return false;

        return assertionKind switch
        {
            "official_decision" => fact.Nature == "nomination" && MatchesDate(StartsOn, fact.Date) && EndsOn is null,
            "assertion" or "official_record" => fact.Nature == "exercice" && MatchesPeriod(fact),
            // The speaker label documents a cited affiliation only, never a period of employment.
            "hearing" or "hearing_list" => fact.Nature is "exercice" or "declaration" or "autre" &&
                StartsOn is null && EndsOn is null && fact.Debut is null && fact.Fin is null &&
                (assertionKind == "hearing" ? citations.Any(c => c.Passage == 2 && c.Quote == passages[1]) :
                    PositionKind is "professional_affiliation" or "institutional_relations"),
            "declaration" => fact.Nature is "declaration" or "exercice" && MatchesPeriod(fact, partialDates: true),
            _ => false
        };
    }

    private bool MatchesPeriod(NormalizedFact fact, bool partialDates = false) =>
        MatchesDate(StartsOn, fact.Debut, partialDates) && MatchesDate(EndsOn, fact.Fin, partialDates) &&
        (StartsOn is null || EndsOn is null || string.CompareOrdinal(StartsOn, EndsOn) <= 0);

    private static bool MatchesDate(string? approved, CitedDate? cited, bool partialDates = false) =>
        approved is null || (partialDates || approved.Length == 10) && approved == cited?.Valeur;
}
