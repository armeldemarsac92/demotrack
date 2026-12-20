namespace Demotrack.Canonical.Ingestion;

internal static class CitedAppointment
{
    // Only a label with wording absent from its cited facts needs the
    // extra question. The verifier still receives no proposed wording.
    internal static bool NeedsForm(List<NormalizedFact> proposals, RawFact[] raw, string holder, int passage) =>
        proposals.Any(f =>
        {
            if (f is not { Nature: "nomination", Modalite: "affirme" } || f.Titulaire != holder ||
                Key(f.Fonction) is not { } label || f.Citations(raw) is not { Length: > 0 } cited ||
                !raw[f.N - 1].Citations.Any(c => c.Passage == passage))
                return false;
            if (Key(f.Qualite) is { } quality)
                return !label.Contains(quality, StringComparison.Ordinal);

            // Older normalizations have no typed quality. A word already used
            // by another component cannot also attest its personal rendering.
            var words = cited.Distinct().SelectMany(c => Terms(Key(c.Quote))).ToList();
            return Terms(label).Any(term => !words.Remove(term));

            static string[] Terms(string? text) => text?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        });

    internal static DecisionReview? Confirm(DecisionReview review, IEnumerable<NormalizedFact> proposals, RawFact[] raw,
        string? passage = null)
    {
        if (review.Verdict != "confirmed" || Key(review.Fonction) is not { } role || !review.Preuves.Any(Personal))
            return null;

        List<(RawCitation[] Proof, string? Date)> support = [];
        string? assignment = null;
        foreach (var fact in proposals)
        {
            if (fact is not { Nature: "nomination", Modalite: "affirme" } || fact.Titulaire != review.Titulaire ||
                Key(fact.Fonction) is not { } label)
                continue;
            var cited = fact.Citations(raw);
            if (cited.Length == 0 || !raw[fact.N - 1].Citations.Any(Personal) ||
                !Agrees(fact, review, raw[fact.N - 1], passage) ||
                !Shared(review, review.Qualite, cited) || !Shared(review, review.Portee, cited) ||
                !Evidence(review, fact, raw[fact.N - 1], role, label))
                continue;

            if (fact.Objet is { } component)
            {
                if (assignment is not null && Key(assignment) != Key(component))
                    return null;
                assignment = component;
            }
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
        // Keep the original excerpt in the independent receipt. The decision
        // uses the complete component identified by both readings.
        return review with { Objet = assignment ?? review.Objet, Date = agreed, Preuves = evidence };

        bool Personal(RawCitation c) => c.Passage == review.Passage && DocumentNormalization.ContainsLiteral(c.Quote, review.Titulaire)
            && (review.Objet is null || DocumentNormalization.ContainsLiteral(c.Quote, review.Objet));
    }

    private static bool Evidence(DecisionReview review, NormalizedFact fact, RawFact direct, string role, string label)
    {
        var scope = Key(review.Portee);
        var remit = Key(fact.Objet ?? review.Objet);
        var office = scope;
        if (scope is not null && !label.Contains(scope, StringComparison.Ordinal))
        {
            if (fact.Organisme is not { } org || !MatchesOffice(review.Portee, org) ||
                !Shared(review, review.Portee, direct.Citations))
                return false;
            office = null;
        }
        if (role == remit)
            return Uncovered(role, scope, label) == "";

        if (Key(review.Qualite) is not { } heading ||
            Uncovered(role, scope, remit) is not { Length: > 0 } form || form != Uncovered(label, office, remit))
            return false;

        // The literal quality is anchored independently in both readings.
        // Only the verifier can attest its personal rendering. Every other
        // part of both labels must still be covered by the cited components.
        var cited = Key(review.Accord) ?? heading;
        var block = " " + form + " ";
        if (form != Uncovered(cited, scope is not null && cited.Contains(scope, StringComparison.Ordinal) ? scope : null, null))
            return false;
        return role.Contains(block, StringComparison.Ordinal) && label.Contains(block, StringComparison.Ordinal) ||
            review.Accord is null && role.Contains(heading, StringComparison.Ordinal) && label.Contains(heading, StringComparison.Ordinal);
    }

    // Mark only whole, attested spans. Never infer their position or generate a title.
    private static string? Uncovered(string label, string? scope, string? remit)
    {
        var rest = label.ToCharArray();
        foreach (var span in new[] { scope, remit })
        {
            if (span is null)
                continue;
            var at = label.IndexOf(span, StringComparison.Ordinal);
            if (at < 0)
                return null;
            rest.AsSpan(at, span.Length).Fill(' ');
        }
        return string.Join(' ', new string(rest).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    internal static bool Agrees(NormalizedFact fact, DecisionReview review, RawFact? direct = null, string? passage = null)
    {
        if (fact.Qualite is not null && Key(fact.Qualite) != Key(review.Qualite) ||
            fact.Portee is not null && Key(fact.Portee) != Key(review.Portee))
            return false;
        if (fact.Objet is null || Key(fact.Objet) == Key(review.Objet))
            return true;

        // A shorter excerpt can support the very same complete title when
        // both readers actually quote the longer assignment with its holder.
        return direct is not null && Key(fact.Fonction) == Key(review.Fonction) &&
            review.Objet is { } excerpt && DocumentNormalization.ContainsLiteral(fact.Objet, excerpt) &&
            (passage is null || DocumentNormalization.ContainsLiteral(passage, excerpt, unique: true)) &&
            direct.Citations.Any(Full) && review.Preuves.Any(Full);

        bool Full(RawCitation c) => c.Passage == review.Passage &&
            DocumentNormalization.ContainsLiteral(c.Quote, review.Titulaire) &&
            DocumentNormalization.ContainsLiteral(c.Quote, fact.Objet) &&
            DocumentNormalization.ContainsLiteral(c.Quote, excerpt, unique: true);
    }

    internal static bool Shared(DecisionReview review, string? text, RawCitation[] cited) =>
        text is null || review.Preuves.Any(p => Heading(review, p, text, cited));

    internal static bool MatchesOffice(string? authority, string organization) =>
        Key(organization) is { } office && Key(authority)?.EndsWith(office, StringComparison.Ordinal) == true;

    private static bool Heading(DecisionReview review, RawCitation p, string? text, RawCitation[] cited) =>
        text is not null && text.Any(char.IsLetter) && p.Passage > 1 && p.Passage <= review.Passage &&
        DocumentNormalization.ContainsLiteral(p.Quote, text) &&
        cited.Any(c => c.Passage == p.Passage && DocumentNormalization.ContainsLiteral(c.Quote, text));

    private static string? Key(string? text) => text?.Any(char.IsLetter) == true
        ? " " + string.Join(' ', text.TrimEnd(' ', ':', ';', ',', '.').Normalize().Replace('’', '\'')
            .ToUpperInvariant().Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)) + " " : null;
}
