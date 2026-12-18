namespace Demotrack.Canonical.Ingestion;

// A nomination can be supported by several lines. Compare each reading with
// the same cited components. Keep the verified title, never generate one.
internal readonly record struct CitedAppointment(string? Quality, string? Authority, string? Remit)
{
    internal static DecisionReview? Confirm(DecisionReview review, IEnumerable<NormalizedFact> proposals, RawFact[] raw)
    {
        if (review.Verdict != "confirmed" || review.Fonction is not { } role || !review.Preuves.Any(Personal))
            return null;

        var title = new CitedAppointment(Key(review.Qualite), Key(review.Portee), Key(review.Objet));
        if (review.Objet is not null && title.Remit is null || title.Supported(role) is not { } confirmed)
            return null;

        List<(RawCitation[] Proof, string? Date)> support = [];
        foreach (var fact in proposals)
        {
            if (fact is not { Nature: "nomination", Modalite: "affirme", Fonction: { } label } ||
                fact.Titulaire != review.Titulaire)
                continue;
            var cited = fact.Citations(raw);
            if (cited.Length == 0 || !raw[fact.N - 1].Citations.Any(Personal) ||
                !Shared(review, review.Qualite, cited) || !Shared(review, review.Portee, cited) ||
                title.Supported(label, Shared(review, review.Portee, raw[fact.N - 1].Citations) ? fact.Organisme : null) != confirmed)
                continue;

            support.Add((cited, DocumentNormalization.CheckDate(cited, fact.Date)?.Valeur));
        }
        if (support.Count == 0)
            return null;

        // An omitted date says nothing. A conflicting date for this same
        // appointment prevents agreement, regardless of proposal order.
        var agreed = review.Date?.Valeur is { } day && support.Any(s => s.Date == day) &&
            support.All(s => s.Date is null || day.StartsWith(s.Date, StringComparison.Ordinal)) ? review.Date : null;
        // A duplicate may cite a neighbour for contrast. Retain the common
        // passages and each independently supported heading, even when repeated.
        var evidence = review.Preuves.Where(p => support.All(s => s.Proof.Any(c => c.Passage == p.Passage)) ||
            support.Any(s => Heading(review, p, review.Qualite, s.Proof) || Heading(review, p, review.Portee, s.Proof) ||
                agreed?.Texte is { } date && s.Date == agreed.Valeur && p.Quote.Contains(date, StringComparison.Ordinal) &&
                    s.Proof.Any(c => c.Passage == p.Passage)) ||
            review.Exceptions?.Any(v => p.Quote.Contains(v, StringComparison.Ordinal)) == true ||
            review.References?.Any(v => p.Quote.Contains(v, StringComparison.Ordinal)) == true).ToArray();
        if (agreed?.Texte is { } text && !evidence.Any(c => c.Quote.Contains(text, StringComparison.Ordinal)))
            agreed = null;
        return review with { Date = agreed, Preuves = evidence };

        bool Personal(RawCitation c) => c.Passage == review.Passage && DocumentNormalization.ContainsLiteral(c.Quote, review.Titulaire)
            && (review.Objet is null || DocumentNormalization.ContainsLiteral(c.Quote, review.Objet));
    }

    internal static bool Shared(DecisionReview review, string? text, RawCitation[] cited) =>
        text is null || review.Preuves.Any(p => Heading(review, p, text, cited));

    internal static bool MatchesOffice(string? authority, string organization) =>
        Key(organization) is { } office && Key(authority)?.EndsWith(office, StringComparison.Ordinal) == true;

    private static bool Heading(DecisionReview review, RawCitation p, string? text, RawCitation[] cited) =>
        text is not null && text.Any(char.IsLetter) && p.Passage > 1 && p.Passage <= review.Passage &&
        DocumentNormalization.ContainsLiteral(p.Quote, text) &&
        cited.Any(c => c.Passage == p.Passage && DocumentNormalization.ContainsLiteral(c.Quote, text));

    // Only whole, quoted components may move. A separately normalized
    // organization also needs the authority in the primary fact's citations.
    private string? Supported(string label, string? organization = null)
    {
        if (Key(label) is not { } name)
            return null;
        var heading = Quality;
        var remit = Remit;
        if (Authority is not null)
        {
            var at = name.IndexOf(Authority, StringComparison.Ordinal);
            if (at != name.LastIndexOf(Authority, StringComparison.Ordinal))
                return null;
            if (at >= 0)
                name = name.Remove(at, Authority.Length - 1);
            else if (organization is null || !MatchesOffice(Authority, organization))
                return null;
            heading = heading?.Replace(Authority, " ", StringComparison.Ordinal);
            remit = remit?.Replace(Authority, " ", StringComparison.Ordinal);
        }

        // A complete personal title includes its own authority. It needs no
        // collective heading, even when the proposal separates the organization.
        if (name == remit && (Authority is null || Remit!.Contains(Authority, StringComparison.Ordinal)))
            return name;
        if (heading is null)
            return null;

        // Each component stays in one piece. An attribution embedded in the
        // middle of a different position changes the meaning of both.
        var position = name;
        if (remit is not null)
        {
            var at = name.IndexOf(remit, StringComparison.Ordinal);
            if (at < 0 || (at != 0 && at + remit.Length != name.Length))
                return null;
            position = name.Remove(at, remit.Length - 1);
        }

        // Both readers must give exactly the same personal form. The existing
        // collective agreement applies only to its attested quality.
        var words = position.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var quoted = heading.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words.Length == quoted.Length && words.Zip(quoted).All(pair =>
            pair.First == pair.Second || pair.Second.EndsWith('S') &&
            (pair.First == pair.Second[..^1] || pair.First == pair.Second[..^1] + "E")) ? name : null;
    }

    private static string? Key(string? text) => text?.Any(char.IsLetter) == true
        ? " " + string.Join(' ', text.TrimEnd(' ', ':', ';', ',', '.').Normalize().Replace('’', '\'')
            .ToUpperInvariant().Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)) + " " : null;
}
