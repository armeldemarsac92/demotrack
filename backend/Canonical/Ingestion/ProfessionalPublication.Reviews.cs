using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static partial class ProfessionalPublication
{
    private static async Task<Review?> ReadIndependentReviewAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, string source, Attribution attribution, DocumentApproval approval, Stored capture,
        string request, Func<bool> permitted, bool mayUpload, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var answer = await ReadAnswerAsync(db, approval, request, token);
        if (answer is null)
            return null;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, DocumentaryFields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw, DocumentaryFields)!;
        var employer = attribution == Attribution.VerifiedPublisher;

        List<Verification> verifications = [];
        Dictionary<(string Holder, int Passage), DecisionReview[]> decisions = [];
        var questions = AffiliationQuestions(capture.Passages, facts, raw, employer);
        if (questions.Length > 0)
        {
            await using var tx = await db.BeginTransactionAsync(token);
            await SnapshotStore.LockSourceAsync(db, tx, source, token);
            if (!permitted())
                return null;
            var holders = questions.Select(q => PendingKey(q.Holder)).Distinct().Order(StringComparer.Ordinal).ToArray();
            await new ProfessionalPublicationRepository(db, tx).ClassifyAsync(approval.DocumentId, holders, token, initial: true);
            await tx.CommitAsync(token);
        }
        var reader = extraction.ForTransfer(mayUpload);
        foreach (var (holder, passage) in questions)
        {
            var independent = await PositionAdmission.ReadIndependentAsync(() =>
                ReadDecisionAsync(db, reader, approval, "affiliation-professionnelle", holder, passage, capture, permitted, token), token);
            if (independent is null)
                continue;
            verifications.Add(independent.Verification);
            decisions.Add((holder, passage), independent.Decisions);
        }
        var people = ResolveAffiliations(capture.Passages, facts, raw, employer, decisions, out var pending);
        if (!permitted())
            return null;

        PublisherReview? publisher = null;
        if (employer && people.Length > 0)
        {
            var certified = await ReadPublisherAsync(db, configuration, extraction, source, approval, capture, people, verifications, token);
            if (certified is null)
                return null;
            (publisher, people) = certified.Value;
        }
        return permitted() ? new Review(answer.Attempt, DocumentExtraction.Digest(answer.Facts), people, pending.Length == 0,
            publisher, verifications.Distinct().ToArray())
        { PendingHolders = pending } : null;
    }

    // null means that proof could not be completed. A completed review of the profile
    // or its legal notice can also establish no attributable professional role.
    private static async Task<(PublisherReview? Publisher, PersonReview[] People)?> ReadPublisherAsync(NpgsqlConnection db,
        IConfiguration configuration, DocumentExtraction extraction, string source, DocumentApproval profileApproval,
        Stored profile, PersonReview[] people, List<Verification> verifications, CancellationToken token)
    {
        var repository = new ProfessionalReadingRepository(db);
        var lead = await repository.LeadAsync(profile, token);
        if (lead is null || profile.Publisher is not { } edition)
            return null;
        var matching = people.Where(p => MatchesLead(p, lead))
            .Select(p => p with
            {
                Facts = p.Facts.Where(f => f.Organization is null ||
                string.Equals(f.Organization, lead.EmployerName, StringComparison.OrdinalIgnoreCase)).ToArray()
            })
            .Where(p => p.Facts.Length > 0).ToArray();
        if (matching.Length != 1)
            return (null, []);

        var profileMetadata = await repository.ProfileAsync(source, profileApproval, token);
        if (profileMetadata is null || !DateTimeOffset.TryParse(profileMetadata.CollectedAt, CultureInfo.InvariantCulture, out var observed) ||
            DateOnly.FromDateTime(observed.UtcDateTime) <= DateOnly.FromDateTime(lead.AfterOn))
            return null;

        var grant = DocumentTransfer.Find(configuration, Authorizations, source + ":" + edition.ExternalId, edition.Sha256, publication: true);
        if (grant is not { MayPublish: true } || grant.Destination != profile.Destination)
            return null;
        var legal = await repository.PublisherAsync(source, lead, profile, edition, grant.Reference, token);
        if (legal is null || !PublisherSiteMatches(lead.WebsiteOrigin, legal.Url, profileMetadata.Url) ||
            !DateTimeOffset.TryParse(legal.CollectedAt, CultureInfo.InvariantCulture, out var legalCollected) ||
            DateOnly.FromDateTime(legalCollected.UtcDateTime) <= DateOnly.FromDateTime(lead.AfterOn))
            return null;

        var input = JsonSerializer.Deserialize<Stored>(legal.Json)!;
        bool Permitted() => grant is { MayPublish: true } && grant.Reference == input.Authorization && grant.Destination == input.Destination &&
            DocumentTransfer.Find(configuration, Authorizations, input.GrantId, input.ArchiveSha256, publication: true) == grant;
        if (!input.PublisherIdentity || !Permitted())
            return null;
        var approval = new DocumentApproval(legal.DocumentId, legal.Sha256, legal.InputSha256);
        var publisherReader = extraction.ForTransfer(grant.Online);
        var reading = await publisherReader.ReadAsync(approval, Permitted, token, requireCurrentEdition: false);
        if (reading is not { Outcome: "normalized", Request: { } request } ||
            await DocumentExtraction.ReconcileAsync(db, approval, request, token) != "normalized")
            return null;
        var answer = await ReadAnswerAsync(db, approval, request, token);
        if (answer is null)
            return null;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, DocumentaryFields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw, DocumentaryFields)!;
        var candidates = facts.SelectMany((fact, i) => fact.Modalite == "affirme" ? fact.Citations(raw)
            .Where(c => DocumentNormalization.Literal([c], lead.EmployerName) is not null && SirenQuoted(c, lead.Siren))
            .Select(c => (Index: i + 1, Citation: c)) : []).ToArray();
        PublisherReview? certified = null;
        var disputed = false;
        foreach (var passage in candidates.GroupBy(item => item.Citation.Passage))
        {
            var independent = await ReadDecisionAsync(db, publisherReader, approval, "editeur-juridique", lead.EmployerName,
                passage.Key, input, Permitted, token);
            if (independent is null)
                return null;
            verifications.Add(independent.Verification);
            var witnesses = passage.Where(item => PublisherConfirms(independent.Decisions, input.Passages,
                lead.EmployerName, lead.Siren, item.Citation)).ToArray();
            if (witnesses.Length > 0)
                certified ??= new(legal.DocumentId, answer.Attempt, DocumentExtraction.Digest(answer.Facts), witnesses[0].Index,
                    lead.Siren, lead.EmployerName, request);
            else if (independent.Decisions.Any(d => d.Verdict != "unknown"))
                disputed = true;
        }
        return !Permitted() ? null : certified is null || disputed ? (null, []) : (certified, matching);
    }

    private static bool MatchesLead(PersonReview person, ProfessionalAffiliationSearch.Lead lead) =>
        person.GivenName.Equals(lead.GivenName.Trim(), StringComparison.OrdinalIgnoreCase) &&
        person.FamilyName.Equals(lead.FamilyName.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SirenQuoted(RawCitation citation, string siren) => siren.Length == 9 && siren.All(char.IsAsciiDigit) &&
        (DocumentNormalization.Literal([citation], siren) is not null ||
         DocumentNormalization.Literal([citation], siren[..3] + " " + siren[3..6] + " " + siren[6..]) is not null);

    private static async Task<Answer?> ReadAnswerAsync(NpgsqlConnection db, DocumentApproval approval, string request,
        CancellationToken token, NpgsqlTransaction? tx = null)
    {
        var answer = await new ProfessionalReadingRepository(db, tx).AnswerAsync(approval, request, token);
        if (answer is null || answer.RawResponse is null || answer.NormalizedResponse is null ||
            CompleteLines<RawFact>(answer.RawResponse) is not { Length: > 0 } raw ||
            CompleteLines<NormalizedFact>(answer.NormalizedResponse) is not { Length: > 0 } proposals ||
            proposals.Any(f => f.N <= 0 || f.N > raw.Length || f.Appuis?.Any(i => i <= 0 || i > raw.Length) == true) ||
            JsonSerializer.Serialize(raw, DocumentaryFields) != JsonSerializer.Serialize(
                JsonSerializer.Deserialize<RawFact[]>(answer.Raw, DocumentaryFields), DocumentaryFields))
            return null;
        return new(answer.Attempt, answer.Facts, answer.Raw);
    }

    private sealed record DecisionReading(Verification Verification, DecisionReview[] Decisions);

    private static async Task<DecisionReading?> ReadDecisionAsync(NpgsqlConnection db,
        DocumentExtraction extraction, DocumentApproval approval, string nature, string holder, int passage, Stored capture,
        Func<bool> permitted, CancellationToken token)
    {
        var reading = await extraction.ReviewAsync(approval, nature, holder, passage, permitted, token);
        if (reading is not { Outcome: "verified", Request: { } request } ||
            request != DocumentExtraction.ReviewRequest(approval, nature, holder, passage, capture.Notice))
            return null;
        var answer = await new ProfessionalReadingRepository(db).DecisionAsync(approval, request, nature, token);
        return answer is not null && answer.Response is not null && permitted() &&
            CompleteDecision(answer.Response, answer.Facts, capture.Passages, holder, passage) is { } decisions
            ? new(new(approval.DocumentId, request, answer.Attempt, DocumentExtraction.Digest(answer.Facts),
                DecisionReview.Question(nature).Generation), decisions) : null;
    }
}
