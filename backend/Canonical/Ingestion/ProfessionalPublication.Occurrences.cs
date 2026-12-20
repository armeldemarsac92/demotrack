using System.Text.Json;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static partial class ProfessionalPublication
{
    private sealed record Admission(SnapshotResult Receipt, string PublicationKey, bool Pending);
    private sealed record VerifiedEdition(ObservationDocument Document, DocumentApproval Approval, Stored Capture,
        string Request, NormalizedFact[] Facts, RawFact[] Raw, DateOnly Observed, PublisherEvidence? Publisher,
        string Edition, string PublicationKey);

    private static async Task<Admission?> PublishOccurrencesAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        ProfessionalPublicationRepository repository, string source, VerifiedEdition input, Review review, CancellationToken token)
    {
        var pending = review.PendingHolders.ToHashSet(StringComparer.Ordinal);
        SnapshotResult? result = null;
        var count = 0;
        foreach (var person in review.People)
        {
            var requests = person.Dependencies.Select(q => DocumentExtraction.ReviewRequest(input.Approval,
                "affiliation-professionnelle", q.Holder, q.Passage, input.Capture.Notice)).ToHashSet(StringComparer.Ordinal);
            var proofs = review.Verifications!.Where(v => v.DocumentId != input.Approval.DocumentId || requests.Contains(v.Request)).ToArray();
            if (requests.Count == 0 || !requests.SetEquals(proofs.Where(v => v.DocumentId == input.Approval.DocumentId).Select(v => v.Request)) ||
                !await repository.ValidAsync(proofs, token))
            {
                pending.Add(PendingKey(person.Holder));
                continue;
            }

            var individual = review with { People = [person], Verifications = proofs, Complete = true };
            var receipt = await PublishOccurrenceAsync(db, tx, repository, source, input, individual, token);
            if (receipt is null)
            {
                pending.Add(PendingKey(person.Holder));
                continue;
            }
            if (receipt.Outcome == "accepted")
            {
                result = receipt;
                count += receipt.Observations;
            }
            else
                result ??= receipt;
        }
        await repository.MarkPendingAsync(input.Approval.DocumentId, input.PublicationKey,
            pending.Order(StringComparer.Ordinal).ToArray(), token);
        if (result is null || pending.Count != 0 && result.Outcome is not ("accepted" or "unchanged"))
            return null;
        return new(result with { Observations = count }, input.PublicationKey, pending.Count != 0);
    }

    private static async Task<SnapshotResult?> PublishOccurrenceAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        ProfessionalPublicationRepository repository, string source, VerifiedEdition input, Review review, CancellationToken token)
    {
        var observations = Map(input.Document, input.Capture, input.Approval, review.People.Single(), input.Facts, input.Raw,
            input.Observed, input.Publisher, input.Edition);
        if (observations is not { Count: > 0 })
            return null;

        var person = observations.OfType<PersonObservation>().Single();
        var key = DocumentExtraction.Digest(person.Evidence.ExternalId);
        var scope = source + ":" + input.Edition + ":" + key;
        if (await repository.AcceptedAsync(source, scope, token) is { } accepted)
            return accepted;
        var document = input.Document with
        {
            Version = MappingVersion + ":review:" + DocumentExtraction.Digest(JsonSerializer.Serialize(review, JsonSerializerOptions.Web))
        };
        var snapshot = new ObservationSnapshot(source, document, observations, observations.Count, 0, new Dictionary<string, int>());
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, null, token);
        if (result.Outcome != "accepted")
            return result;

        var id = input.Approval.DocumentId;
        await repository.RecordAsync(result.BatchId!.Value, id, input.PublicationKey, key, input.Request, review, token);
        var message = ObservationBatchAccepted.Create(result.BatchId.Value, source, result.Revision);
        // Keep the existing job resumable through a crash before remaining questions or comparisons.
        await DocumentAdmission.FinishAsync(db, tx, [id], "admitted", token, message.EventId, [id]);
        return result;
    }

    private static List<Observation>? Map(ObservationDocument document, Stored capture, DocumentApproval approval,
        PersonReview person, NormalizedFact[] facts, RawFact[] raw, DateOnly observed, PublisherEvidence? publisher, string edition)
    {
        var observations = new List<Observation>();
        var indexes = new HashSet<int>();
        var holder = person.Holder;
        if (string.IsNullOrWhiteSpace(person.GivenName) || string.IsNullOrWhiteSpace(person.FamilyName) ||
            person.Facts is not { Length: > 0 })
            return null;
        CitedSpan? occurrence = null;
        foreach (var check in person.Facts)
        {
            if (check is null || !indexes.Add(check.Index) || check.Nature != "exercice" ||
                publisher is null && check.Organization is null || check.StartsOn is not null || check.EndsOn is not null ||
                !check.Matches(holder, publisher is null ? "assertion" : "declaration", facts, raw, capture.Passages) ||
                facts[check.Index - 1].Fin is not null)
                return null;
            var citations = facts[check.Index - 1].Citations(raw);
            var mentions = citations.Where(c => Mentions(c, holder, check.Title, check.Organization)).ToArray();
            if (HolderOccurrence(capture.Passages, mentions, holder) is not { } span ||
                occurrence is not null && occurrence != span)
                return null;
            occurrence = span;
            var personKey = edition + ":person:" + DocumentExtraction.Digest(JsonSerializer.Serialize(new { holder, span }));
            var locator = string.Join(" ; ", check.Passages.Order().Select(i => capture.Locators[i - 1]));
            var proof = new CapturedStatement(approval, capture.Aliases,
                check.Passages.Select(i => new RawCitation(i, capture.Passages[i - 1])).ToArray());
            ObservationEvidence Evidence(string key) => new(key, locator, "declaration", observed, [],
                SourceRecordId: document.ExternalId, Capture: proof);
            var organization = publisher?.EmployerName ?? check.Organization!;
            if (publisher is not null && check.Organization is not null &&
                !string.Equals(check.Organization, organization, StringComparison.OrdinalIgnoreCase))
                return null;
            var organizationKey = personKey + ":organization:" + DocumentExtraction.Digest(organization);
            if (!observations.Any(o => o.Evidence.ExternalId == personKey))
                observations.Add(new PersonObservation(Evidence(personKey), personKey, person.GivenName, person.FamilyName));
            if (!observations.Any(o => o.Evidence.ExternalId == organizationKey))
                observations.Add(new OrganizationObservation(publisher is null ? Evidence(organizationKey) :
                    Evidence(organizationKey) with { Capture = null, Locator = publisher.Locator }, organizationKey, organization,
                    "documented_organization", "unknown", null, [], publisher is null ? [] : ["siren:" + publisher.Siren]));
            var positionKey = organizationKey + ":position:" + DocumentExtraction.Digest(check.Title);
            if (observations.Any(o => o.Evidence.ExternalId == positionKey))
                continue;
            observations.Add(new PositionObservation(Evidence(positionKey), personKey, organizationKey, check.Title,
                "professional_affiliation", publisher is null ? "unknown" : "observed_current", SourcePublishedOn: document.PublishedOn));
        }
        return observations;
    }
}
