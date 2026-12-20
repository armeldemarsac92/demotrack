using System.Text.Json;
using System.Text.RegularExpressions;

namespace Demotrack.Canonical.Ingestion;

internal static partial class ProfessionalPublication
{
    private static readonly JsonSerializerOptions DocumentaryFields = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private sealed record Candidate(NormalizedFact Fact, PositionVerification Check, RawCitation[] Mentions, CitedSpan Occurrence);

    private static Candidate[] Candidates(string[] passages, NormalizedFact[] facts, RawFact[] raw, bool publisher) =>
        facts.Select((fact, i) => (Fact: fact, Index: i + 1))
            .Where(item => item.Fact is
            {
                Nature: "exercice", Modalite: "affirme", Titulaire: not null,
                Fonction: not null, Fin: null, Representant: null
            } && (publisher || item.Fact.Organisme is not null))
            .Select(item =>
            {
                var fact = item.Fact;
                var citations = fact.Citations(raw);
                var check = new PositionVerification(item.Index, citations.Select(c => c.Passage).Distinct().ToArray(),
                    "exercice", fact.Fonction!, fact.Organisme);
                var mentions = citations.Where(c => DecisionReview.HasHolder(passages, fact.Titulaire!, c.Passage) &&
                    Mentions(c, fact.Titulaire!, fact.Fonction!, fact.Organisme)).ToArray();
                return HolderOccurrence(passages, mentions, fact.Titulaire!) is { } occurrence &&
                    check.Matches(fact.Titulaire!, publisher ? "declaration" : "assertion", facts, raw, passages)
                    ? new Candidate(fact, check, mentions, occurrence) : null;
            }).OfType<Candidate>().ToArray();

    internal static (string Holder, int Passage)[] AffiliationQuestions(string[] passages, NormalizedFact[] facts, RawFact[] raw,
        bool publisher) => Candidates(passages, facts, raw, publisher)
            .Select(c => (c.Fact.Titulaire!, c.Occurrence.Passage)).Distinct().ToArray();

    internal static PersonReview[] ResolveAffiliations(string[] passages, NormalizedFact[] facts, RawFact[] raw, bool publisher,
        IReadOnlyDictionary<(string Holder, int Passage), DecisionReview[]> answers) =>
        ResolveAffiliations(passages, facts, raw, publisher, answers, out _);

    // Missing answers only suspend occurrences they can affect. An explicit
    // abstention is a completed decision and does not schedule another request.
    private static PersonReview[] ResolveAffiliations(string[] passages, NormalizedFact[] facts, RawFact[] raw, bool publisher,
        IReadOnlyDictionary<(string Holder, int Passage), DecisionReview[]> answers, out string[] pendingHolders)
    {
        var candidates = Candidates(passages, facts, raw, publisher);
        var missing = candidates.Where(c =>
            !answers.TryGetValue((c.Fact.Titulaire!, c.Occurrence.Passage), out var readings) || readings.Length == 0 ||
            readings.Any(d => !d.Anchored(passages, c.Fact.Titulaire!, c.Occurrence.Passage))).ToArray();
        var held = candidates.Where(c => missing.Any(unknown => SharesEvidence(c, unknown))).ToHashSet();
        pendingHolders = held.Select(c => PendingKey(c.Fact.Titulaire!)).Distinct().Order(StringComparer.Ordinal).ToArray();
        var accepted = new List<(Candidate Candidate, DecisionReview Person)>();
        foreach (var candidate in candidates)
        {
            if (held.Contains(candidate))
                continue;
            var fact = candidate.Fact;
            var passage = candidate.Occurrence.Passage;
            var decisions = answers[(fact.Titulaire!, passage)];
            var witnesses = decisions.Where(d => d.Verdict == "confirmed" && d.Objet == fact.Fonction &&
                d.Portee == fact.Organisme && !string.IsNullOrWhiteSpace(d.Prenom) && !string.IsNullOrWhiteSpace(d.Nom) &&
                ConfirmsOccurrence(candidate, d)).ToArray();
            if (witnesses is not [var person] || decisions.Any(d => d != person &&
                (d.Verdict != "confirmed" && (d.Objet is null || d.Objet == fact.Fonction) ||
                 d.Objet is { } title && d.Preuves.Any(c => c.Passage == passage &&
                   candidate.Mentions.Any(m => SameOccurrence(passages, m, fact.Fonction!, c, title))))))
                continue;
            accepted.Add((candidate, person));
        }

        return accepted.Where(item => !facts.Any(other => Conflicts(item.Candidate, other)))
            .Where(item => !accepted.Any(other => other.Candidate.Occurrence.Overlaps(item.Candidate.Occurrence) &&
                (other.Person.Prenom, other.Person.Nom) != (item.Person.Prenom, item.Person.Nom)))
            .GroupBy(item => (item.Person.Prenom, item.Person.Nom, item.Candidate.Occurrence))
            .OrderBy(people => people.Key.Occurrence.Passage).ThenBy(people => people.Key.Occurrence.Start)
            .Select(people => new PersonReview(people.Key.Prenom!, people.Key.Nom!,
                people.Select(p => p.Candidate.Check).OrderBy(f => f.Title, StringComparer.Ordinal)
                    .ThenBy(f => f.Organization, StringComparer.Ordinal).ThenBy(f => f.Index).ToArray())
            {
                // A competing reader's abstention can be necessary to publish this occurrence.
                // Keep exactly the questions whose absence would suspend any of its roles.
                Dependencies = candidates.Where(other => people.Any(p => SharesEvidence(p.Candidate, other)))
                    .Select(c => (c.Fact.Titulaire!, c.Occurrence.Passage)).Distinct().ToArray()
            })
            .ToArray();

        bool SharesEvidence(Candidate candidate, Candidate other) =>
            PositionAdmission.MayShareWords([candidate.Occurrence], [other.Occurrence]) ||
            publisher && PendingKey(candidate.Fact.Titulaire!) == PendingKey(other.Fact.Titulaire!) ||
            candidate.Mentions.Any(a => other.Mentions.Any(b =>
                SameOccurrence(passages, a, candidate.Fact.Fonction!, b, other.Fact.Fonction!)));

        bool ConfirmsOccurrence(Candidate candidate, DecisionReview review)
        {
            var fact = candidate.Fact;
            var proofs = review.Preuves.Where(c => c.Passage == candidate.Occurrence.Passage &&
                Mentions(c, fact.Titulaire!, fact.Fonction!, fact.Organisme)).ToArray();
            return HolderOccurrence(passages, proofs, fact.Titulaire!) == candidate.Occurrence &&
                proofs.Any(c => candidate.Mentions.Any(m => SameOccurrence(passages, m, fact.Fonction!, c, fact.Fonction!)));
        }

        bool Conflicts(Candidate candidate, NormalizedFact other)
        {
            var fact = candidate.Fact;
            if (other.Titulaire != fact.Titulaire || other.Fonction is not { } title ||
                other.Nature == fact.Nature && other.Modalite == fact.Modalite && other.Fonction == fact.Fonction &&
                other.Organisme == fact.Organisme && other.Fin == fact.Fin && other.Representant == fact.Representant)
                return false;
            return other.Citations(raw).Any(c => Mentions(c, other.Titulaire!, title, other.Organisme) &&
                candidate.Mentions.Any(m => SameOccurrence(passages, m, fact.Fonction!, c, title)));
        }
    }

    internal static string PendingKey(string holder) => DocumentExtraction.Digest(ObservationNames.Normalize(holder));

    private static bool Mentions(RawCitation citation, string holder, string title, string? organization) =>
        DocumentNormalization.Literal([citation], holder) is not null &&
        DocumentNormalization.Literal([citation], title) is not null &&
        (organization is null || DocumentNormalization.Literal([citation], organization) is not null);

    // A name can designate several people in one edition, even in one passage.
    // Without a unique literal occurrence, the citations cannot identify a subject for publication.
    private static CitedSpan? HolderOccurrence(string[] passages, RawCitation[] mentions, string holder) =>
        mentions.SelectMany(c => Spans(passages, c, holder)).Distinct().Take(2).ToArray() is [var span] ? span : null;

    private static bool SameOccurrence(string[] passages, RawCitation first, string firstTitle, RawCitation second, string secondTitle) =>
        first.Passage == second.Passage && first.Passage > 0 && first.Passage <= passages.Length &&
        Spans(passages, first, firstTitle).Any(a => Spans(passages, second, secondTitle).Any(a.Overlaps));

    // Compare the literal spans in their one common passage, including PDF whitespace
    // normalization. Two different occurrences of the same title remain distinguishable.
    private static IEnumerable<CitedSpan> Spans(string[] passages, RawCitation citation, string title)
    {
        var quote = Regex.Replace(citation.Quote, @"\s+", " ");
        var passage = Regex.Replace(passages[citation.Passage - 1], @"\s+", " ");
        foreach (var span in DocumentNormalization.Occurrences(citation.Passage, quote, title))
            for (var offset = passage.IndexOf(quote, StringComparison.Ordinal); offset >= 0;
                offset = passage.IndexOf(quote, offset + 1, StringComparison.Ordinal))
                yield return new(citation.Passage, span.Start + offset, span.End + offset);
    }

    internal static bool PublisherSiteMatches(string? website, string legalUrl, string profileUrl) =>
        Uri.TryCreate(website, UriKind.Absolute, out var origin) && origin.Scheme is "http" or "https" &&
        origin.IsDefaultPort && origin.UserInfo.Length == 0 &&
        Uri.TryCreate(legalUrl, UriKind.Absolute, out var legal) && Uri.TryCreate(profileUrl, UriKind.Absolute, out var profile) &&
        legal != profile && OnSite(legal, origin) && OnSite(profile, origin);

    // The acquisition normalizes the registered site's scheme to HTTPS.
    private static bool OnSite(Uri page, Uri origin) => page.Scheme == "https" && page.IsDefaultPort &&
        page.UserInfo.Length == 0 && page.IdnHost == origin.IdnHost;

    internal static bool PublisherConfirms(DecisionReview[] decisions, string[] passages, string holder, string siren, RawCitation citation) =>
        decisions is [var decision] && decision.Anchored(passages, holder, citation.Passage) && decision.Verdict == "confirmed" &&
        decision.Prenom is null && decision.Nom is null && decision.Portee is null &&
        decision.Objet is { } identifier && string.Concat(identifier.Where(c => !char.IsWhiteSpace(c))) == siren &&
        decision.Preuves.Any(c => c.Passage == citation.Passage && DocumentNormalization.Literal([c], holder) is not null &&
            SirenQuoted(c, siren) && (citation.Quote.Contains(c.Quote, StringComparison.Ordinal) ||
                c.Quote.Contains(citation.Quote, StringComparison.Ordinal)));

    // A completed provider envelope can still contain broken lines. The generic
    // conversion intentionally salvages valid lines; replacement also requires
    // that every line of this particular independent answer was read and anchored.
    internal static DecisionReview[]? CompleteDecision(string response, string anchored, string[] passages, string holder, int passage)
    {
        var lines = CompleteLines<DecisionReview>(response);
        if (lines is null || lines.Length == 0 || lines.Any(d => !d.Anchored(passages, holder, passage) || d.Date is not null ||
            d.Exceptions is { Length: > 0 } || d.References is { Length: > 0 }))
            return null;
        var distinct = lines.DistinctBy(d => JsonSerializer.Serialize(d, DocumentaryFields)).ToArray();
        var stored = JsonSerializer.Deserialize<DecisionReview[]>(anchored, DocumentaryFields);
        return stored is not null && JsonSerializer.Serialize(stored, DocumentaryFields) == JsonSerializer.Serialize(distinct, DocumentaryFields)
            ? distinct : null;
    }

    private static T[]? CompleteLines<T>(string response) where T : class
    {
        try
        {
            var body = JsonElement.Parse(response, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!ArchivedDocumentAnalysis.HasValue(body, "model", LunaResponses.Model) ||
                ArchivedDocumentAnalysis.ReadCompletedText(response) is not { } text)
                return null;
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonSerializer.Deserialize<T>(line, DocumentaryFields)).ToArray();
            return lines.All(line => line is not null) ? lines.Cast<T>().ToArray() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
